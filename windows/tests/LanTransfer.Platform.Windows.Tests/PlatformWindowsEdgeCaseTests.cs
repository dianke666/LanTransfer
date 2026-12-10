using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Platform.Windows.Files;
using LanTransfer.Platform.Windows.Network;
using LanTransfer.Platform.Windows.Security;
using LanTransfer.Platform.Windows.Settings;
using LanTransfer.Platform.Windows.Storage;
using LanTransfer.Platform.Windows.SystemServices;
using LanTransfer.Protocol;
using LanTransfer.Testing;
using Xunit;

namespace LanTransfer.Platform.Windows.Tests;

/// <summary>Windows 平台层边界情况：记录条数上限、删除会话、身份读取错误分类、缓存删除范围、剪贴板读取边界、防火墙规则归属、监听容错、日志轮转。</summary>
public sealed class PlatformWindowsEdgeCaseTests : IDisposable
{
    private const int ProfilePrivate = 2;
    private const int ProfilePublic = 4;
    private const int ProtoTcp = 6;
    private const int ProtoUdp = 17;
    private const int DirIn = 1;
    private const int ActionBlock = 0;
    private const int ActionAllow = 1;

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lt-win-edge-{Guid.NewGuid():N}");

    public PlatformWindowsEdgeCaseTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static DeviceId Peer(byte b) => new(Bytes16.Of(Enumerable.Repeat(b, 16).ToArray()));

    private static TextRecord Text(DeviceId peer, byte id, long recordedAt) =>
        new(0, peer, "p", new MessageId(Bytes16.Of(Enumerable.Repeat(id, 16).ToArray())), Direction.Receive, Bytes.Of(StrictUtf8.Encode($"m{id}")), recordedAt, new RecordTime(recordedAt, 0), TextStatus.Received);

    // D5：List(limit) 返回最新的 limit 条记录，按从早到晚排列
    [Fact]
    public void HistoryList_returns_newest_limit_records_in_ascending_order()
    {
        using var db = new SqliteDatabase(Path.Combine(_tempDir, "newest.db"), new FakeClock());
        var history = new SqliteHistoryStore(db);
        var tasks = new SqliteTaskStore(db);
        var peer = Peer(0x01);

        // 写入顺序与记录时间不一致，验证按 recorded_at 而不是写入顺序取最新
        foreach (var (id, at) in new (byte, long)[] { (1, 500), (2, 100), (3, 300), (4, 700), (5, 200) })
        {
            Assert.IsType<StoreResult.Ok>(history.AppendText(Text(peer, id, at)));
        }

        var tid = new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0x90, 16).ToArray()));
        var f = new TransferFile(tid, 0, 0, "f.bin", 8, "application/octet-stream", null, FileState.Completed, 8);
        Assert.IsType<StoreResult.Ok>(tasks.Save(new TransferTask(tid, peer, "p", Direction.Receive, TaskState.Completed, null, DirRef.Default.Instance, new RecordTime(600, 0), 600, new ValueList<TransferFile>([f]))));

        var items = Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List(3)).Items;
        var times = items.Select(r => r switch
        {
            HistoryRecord.Text t => t.Record.RecordedAt.UtcMs,
            HistoryRecord.File fr => fr.Record.RecordedAt.UtcMs,
            _ => -1,
        }).ToArray();
        Assert.Equal(new[] { 500L, 600L, 700L }, times);
        Assert.IsType<HistoryRecord.File>(items[1]);

        var all = Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List()).Items;
        Assert.Equal(6, all.Count);
        Assert.Equal(100L, Assert.IsType<HistoryRecord.Text>(all[0]).Record.RecordedAt.UtcMs);
    }

    // D8：删除会话同时删除该对端待发送的取消通知，其他对端不受影响
    [Fact]
    public void DeletePeerRecords_also_removes_pending_cancels_of_that_peer_only()
    {
        using var db = new SqliteDatabase(Path.Combine(_tempDir, "pc.db"), new FakeClock());
        var history = new SqliteHistoryStore(db);
        var tasks = new SqliteTaskStore(db);
        var peerA = Peer(0x0A);
        var peerB = Peer(0x0B);
        var t1 = new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0x31, 16).ToArray()));
        var t2 = new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0x32, 16).ToArray()));
        Assert.IsType<StoreResult.Ok>(tasks.AddPendingCancel(peerA, t1));
        Assert.IsType<StoreResult.Ok>(tasks.AddPendingCancel(peerB, t2));
        Assert.IsType<StoreResult.Ok>(history.AppendText(Text(peerA, 1, 10)));

        Assert.IsType<StoreResult.Ok>(history.DeletePeerRecords(peerA));

        Assert.Empty(tasks.TakePendingCancels(peerA));
        Assert.Equal(new[] { t2 }, tasks.TakePendingCancels(peerB));
        Assert.Empty(Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List()).Items);
    }

    // D4：文件被占用等暂时性错误不生成新身份，也不改动原文件
    [Fact]
    public void DpapiIdentityStore_transient_read_error_keeps_identity_and_reports_save_failed()
    {
        var settings = new JsonSettingsStore(Path.Combine(_tempDir, "settings.json"));
        var idPath = Path.Combine(_tempDir, "identity.bin");
        var created = Assert.IsType<IdentityLoad.Created>(new DpapiIdentityStore(idPath, settings, new SeededRng(7)).LoadOrCreate());
        var original = File.ReadAllBytes(idPath);

        using (new FileStream(idPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failed = Assert.IsType<IdentityLoad.SaveFailed>(new DpapiIdentityStore(idPath, settings, new SeededRng(8)).LoadOrCreate());
            Assert.False(failed.Corrupted);
        }

        Assert.Equal(original, File.ReadAllBytes(idPath));
        Assert.False(File.Exists(DpapiIdentityStore.BackupPath(idPath)));

        // 占用解除后重试得到原身份
        var loaded = Assert.IsType<IdentityLoad.Loaded>(new DpapiIdentityStore(idPath, settings, new SeededRng(9)).LoadOrCreate());
        Assert.Equal(created.Identity.DeviceId, loaded.Identity.DeviceId);
    }

    // D4：格式正确但 DPAPI 数据无效视为损坏：重置身份，并把原文件备份为 .bak
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DpapiIdentityStore_corrupt_file_is_backed_up_before_reset(bool validHeader)
    {
        var settings = new JsonSettingsStore(Path.Combine(_tempDir, "settings.json"));
        var idPath = Path.Combine(_tempDir, "identity.bin");
        byte[] corrupt;
        if (validHeader)
        {
            corrupt = new byte[1 + 16 + 32 + 64];
            corrupt[0] = 1;
            for (var i = 1; i < corrupt.Length; i++)
            {
                corrupt[i] = (byte)(i * 37);
            }
        }
        else
        {
            corrupt = [1, 2, 3, 4, 5];
        }

        File.WriteAllBytes(idPath, corrupt);
        File.WriteAllBytes(DpapiIdentityStore.BackupPath(idPath), [9, 9, 9]);

        Assert.IsType<IdentityLoad.ResetCorrupted>(new DpapiIdentityStore(idPath, settings, new SeededRng(11)).LoadOrCreate());
        Assert.Equal(corrupt, File.ReadAllBytes(DpapiIdentityStore.BackupPath(idPath)));
        Assert.IsType<IdentityLoad.Loaded>(new DpapiIdentityStore(idPath, settings, new SeededRng(12)).LoadOrCreate());
    }

    [Fact]
    public void Dpapi_invalid_data_codes_are_classified_as_corrupt()
    {
        Assert.True(DpapiIdentityStore.IsInvalidDataError(13));
        Assert.True(DpapiIdentityStore.IsInvalidDataError(unchecked((int)0x8007000D)));
        Assert.True(DpapiIdentityStore.IsInvalidDataError(unchecked((int)0x80090005)));
        Assert.False(DpapiIdentityStore.IsInvalidDataError(32)); // ERROR_SHARING_VIOLATION
        Assert.False(DpapiIdentityStore.IsInvalidDataError(unchecked((int)0x8009000B))); // NTE_BAD_KEY_STATE：暂时性
        Assert.False(DpapiIdentityStore.IsInvalidDataError(unchecked((int)0x80070002)));
    }

    // W12：只删除缓存根目录的直接子目录
    [Fact]
    public void OutgoingTextCache_delete_only_removes_direct_child_directories_of_root()
    {
        var root = Path.Combine(_tempDir, "outgoing-text");
        var cache = new WindowsOutgoingTextCache(root);
        var ok = Assert.IsType<WriteResult<SourceRef>.Ok>(cache.Write("d1", "a.txt", "hi"u8));
        Assert.IsType<WriteResult<SourceRef>.Ok>(cache.Write("d2", "b.txt", "hi"u8));

        // 直接位于根目录的文件：拒绝，根目录与其他子目录保留
        var inRoot = Path.Combine(root, "stray.txt");
        File.WriteAllText(inRoot, "x");
        Assert.False(cache.Delete(new SourceRef(inRoot)));
        Assert.True(Directory.Exists(Path.Combine(root, "d2")));

        // 更深层的文件：拒绝，不删除其上级子目录
        var nestedDir = Path.Combine(root, "d2", "inner");
        Directory.CreateDirectory(nestedDir);
        var nested = Path.Combine(nestedDir, "c.txt");
        File.WriteAllText(nested, "x");
        Assert.False(cache.Delete(new SourceRef(nested)));
        Assert.True(File.Exists(nested));

        // 根目录之外：拒绝
        var outside = Path.Combine(_tempDir, "outside", "o.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "x");
        Assert.False(cache.Delete(new SourceRef(outside)));
        Assert.True(File.Exists(outside));

        // 正常引用：删除所在子目录
        Assert.True(cache.Delete(ok.Value));
        Assert.False(Directory.Exists(Path.Combine(root, "d1")));
        Assert.True(Directory.Exists(root));
        Assert.True(File.Exists(inRoot));
    }

    // W11：CF_UNICODETEXT 按 GlobalSize 限定长度，并在第一个 NUL 处截止
    [Fact]
    public void Clipboard_unicode_read_is_bounded_by_global_size_and_stops_at_nul()
    {
        Assert.Equal("AB", ReadFromGlobal(Encoding.Unicode.GetBytes("AB\0CD")));

        // 不以 NUL 结尾的数据：不越过内存块读取
        var unterminated = Encoding.Unicode.GetBytes("ABCD");
        var h = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (UIntPtr)unterminated.Length);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            CopyInto(h, unterminated);
            var size = (long)(ulong)GlobalSize(h);
            var text = Win32Clipboard.ReadUnicodeFromGlobal(h);
            Assert.NotNull(text);
            Assert.StartsWith("ABCD", text, StringComparison.Ordinal);
            Assert.True(text.Length <= size / 2);
        }
        finally
        {
            GlobalFree(h);
        }

        Assert.Equal(string.Empty, ReadFromGlobal([0, 0, 0x41, 0]));
    }

    // W3：用户自己的阻止规则不触发修复；系统弹窗生成的阻止规则与本程序规则组需要修复
    [Fact]
    public void Firewall_evaluate_ignores_user_block_rules_but_flags_prompt_block_rules()
    {
        var exe = @"C:\Program Files\LanTransfer\LanTransfer.exe";
        var promptNames = FirewallManager.PromptRuleNames(exe).Append("LanTransfer").ToList();
        const int both = ProfilePrivate | ProfilePublic;
        var allowTcp = new FirewallRuleInfo(FirewallManager.TcpRuleName, FirewallManager.RuleGroup, exe, true, DirIn, ActionAllow, ProtoTcp, both);
        var allowUdp = new FirewallRuleInfo(FirewallManager.UdpRuleName, FirewallManager.RuleGroup, exe, true, DirIn, ActionAllow, ProtoUdp, both);
        var userBlock = new FirewallRuleInfo("阻止公用网络", string.Empty, exe, true, DirIn, ActionBlock, ProtoTcp, ProfilePublic);
        var promptBlock = new FirewallRuleInfo("LanTransfer", string.Empty, exe, true, DirIn, ActionBlock, ProtoUdp, ProfilePublic);
        var otherAppPromptBlock = promptBlock with { ApplicationName = @"C:\Other\LanTransfer.exe" };

        Assert.Equal(FirewallStatus.Ok, FirewallManager.Evaluate([allowTcp, allowUdp], both, exe, promptNames));
        Assert.Equal(FirewallStatus.Ok, FirewallManager.Evaluate([allowTcp, allowUdp, userBlock], both, exe, promptNames));
        Assert.Equal(FirewallStatus.Ok, FirewallManager.Evaluate([allowTcp, allowUdp, otherAppPromptBlock], both, exe, promptNames));
        Assert.Equal(FirewallStatus.NeedsRepair, FirewallManager.Evaluate([allowTcp, allowUdp, promptBlock], both, exe, promptNames));
        Assert.Equal(FirewallStatus.NeedsRepair, FirewallManager.Evaluate([allowTcp], both, exe, promptNames));
        Assert.Equal(FirewallStatus.NeedsRepair, FirewallManager.Evaluate([allowTcp, allowUdp with { Enabled = false }], both, exe, promptNames));
        // 只开启了专用网络防火墙时，公用网络上的阻止规则不参与检查
        Assert.Equal(FirewallStatus.Ok, FirewallManager.Evaluate([allowTcp, allowUdp, promptBlock], ProfilePrivate, exe, promptNames));

        Assert.Equal(FirewallRuleOwner.AppGroup, FirewallManager.Classify(allowTcp, exe, promptNames));
        Assert.Equal(FirewallRuleOwner.SystemPrompt, FirewallManager.Classify(promptBlock, exe, promptNames));
        Assert.Equal(FirewallRuleOwner.SystemPrompt, FirewallManager.Classify(promptBlock with { Name = "lantransfer.EXE" }, exe, promptNames));
        Assert.Equal(FirewallRuleOwner.Other, FirewallManager.Classify(userBlock, exe, promptNames));
        Assert.Equal(FirewallRuleOwner.Other, FirewallManager.Classify(otherAppPromptBlock, exe, promptNames));
    }

    // W9：ShellExecuteEx 错误映射
    [Fact]
    public void ShellExecute_errors_map_to_locate_results()
    {
        Assert.Equal(LocateResult.NoHandler, ShellFileLocator.MapShellExecuteError(1155, 0));
        Assert.Equal(LocateResult.NoHandler, ShellFileLocator.MapShellExecuteError(0, 31));
        Assert.Equal(LocateResult.NotFound, ShellFileLocator.MapShellExecuteError(2, 2));
        Assert.Equal(LocateResult.NoAccess, ShellFileLocator.MapShellExecuteError(5, 5));
        Assert.Equal(LocateResult.Ok, ShellFileLocator.MapShellExecuteError(1223, 0));
        Assert.Equal(LocateResult.NoHandler, ShellFileLocator.MapShellExecuteError(87, 0));
    }

    // W8：管道名称区分会话与用户；监听失败的重试间隔逐步增加且有上限
    [Fact]
    public void SingleInstance_pipe_is_per_session_and_user_and_retry_backs_off()
    {
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.Contains($".{proc.SessionId}.", SingleInstance.PipeName, StringComparison.Ordinal);
        Assert.EndsWith(identity.User!.Value, SingleInstance.PipeName, StringComparison.Ordinal);

        Assert.Equal(200, SingleInstance.ListenRetryDelayMs(1));
        Assert.Equal(400, SingleInstance.ListenRetryDelayMs(2));
        Assert.Equal(30_000, SingleInstance.ListenRetryDelayMs(9));
        Assert.Equal(30_000, SingleInstance.ListenRetryDelayMs(1_000));
    }

    // W1：被对端重置的入站连接不结束监听；关闭监听后才返回 null
    [Fact]
    public async Task TcpListener_keeps_accepting_after_reset_connections_and_returns_null_only_when_closed()
    {
        var transport = new WindowsTransport(new FakeNetworkMonitor());
        var listener = transport.Listen([0]);
        Assert.NotNull(listener);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            for (var round = 0; round < 3; round++)
            {
                // 连接后立即以 RST 关闭，再建立一个正常连接
                using (var reset = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                    await reset.ConnectAsync(new IPEndPoint(IPAddress.Loopback, listener.Port), cts.Token);
                    reset.LingerState = new LingerOption(true, 0);
                }

                using var good = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await good.ConnectAsync(new IPEndPoint(IPAddress.Loopback, listener.Port), cts.Token);
                var goodPort = ((IPEndPoint)good.LocalEndPoint!).Port;

                // 被重置的连接可能被接受也可能被系统丢弃；无论哪种，监听都要继续并最终接受正常连接
                var accepted = false;
                for (var i = 0; i < 2 && !accepted; i++)
                {
                    var conn = await listener.AcceptAsync(cts.Token);
                    Assert.NotNull(conn);
                    accepted = conn.Remote.Port == goodPort;
                    conn.Close();
                }

                Assert.True(accepted);
            }

            var pending = listener.AcceptAsync(cts.Token).AsTask();
            listener.Close();
            Assert.Null(await pending);
            Assert.Null(await listener.AcceptAsync(cts.Token));
        }
        finally
        {
            listener.Close();
        }
    }

    // W10：UDP 发现端口独占，本机其他套接字即使设置 SO_REUSEADDR 也无法绑定同一端口
    [Fact]
    public void Udp_endpoint_binds_port_exclusively()
    {
        int port;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Any, 0));
            port = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        var transport = new WindowsTransport(new FakeNetworkMonitor());
        var ep = Assert.IsType<UdpOpenResult.Ok>(transport.OpenUdp(port)).Endpoint;
        try
        {
            using var intruder = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            intruder.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            Assert.Throws<SocketException>(() => intruder.Bind(new IPEndPoint(IPAddress.Any, port)));
        }
        finally
        {
            ep.Close();
        }
    }

    // W5：日志超过上限时轮转为 .1，并保留最新的内容
    [Fact]
    public void RollingFileLog_rotates_when_exceeding_limit()
    {
        var path = Path.Combine(_tempDir, "logs", "app.log");
        var log = new RollingFileLog(path, maxBytes: 2048);
        for (var i = 0; i < 40; i++)
        {
            log.Write("test", $"entry-{i:D3}-" + new string('x', 100), i == 39 ? new InvalidOperationException("boom") : null);
        }

        Assert.True(File.Exists(path + ".1"));
        Assert.True(new FileInfo(path).Length <= 2048);
        Assert.True(new FileInfo(path + ".1").Length <= 2048);
        var current = File.ReadAllText(path);
        Assert.Contains("entry-039", current, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", current, StringComparison.Ordinal);
    }

    private static string? ReadFromGlobal(byte[] data)
    {
        var h = GlobalAlloc(0x0002 | 0x0040 /* GMEM_MOVEABLE | GMEM_ZEROINIT */, (UIntPtr)data.Length);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            CopyInto(h, data);
            return Win32Clipboard.ReadUnicodeFromGlobal(h);
        }
        finally
        {
            GlobalFree(h);
        }
    }

    private static void CopyInto(IntPtr h, byte[] data)
    {
        var ptr = GlobalLock(h);
        Assert.NotEqual(IntPtr.Zero, ptr);
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            GlobalUnlock(h);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
}
