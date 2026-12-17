using FsCheck;
using FsCheck.Fluent;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Platform.Windows.Files;
using LanTransfer.Platform.Windows.Security;
using LanTransfer.Platform.Windows.Settings;
using LanTransfer.Platform.Windows.Storage;
using LanTransfer.Platform.Windows.SystemServices;
using LanTransfer.Protocol;
using LanTransfer.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LanTransfer.Platform.Windows.Tests;

/// <summary>Windows 平台适配与存储层测试（任务 21.4–21.6、30.5、30.8）。</summary>
public sealed class PlatformWindowsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lt-win-tests-{Guid.NewGuid():N}");

    public PlatformWindowsTests()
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

    // Feature: lan-file-transfer, Property 48: 传输记录存储
    // Validates: Requirements 11.8, 20.1, 20.2, 20.3, 20.4, 20.5, 20.7
    [Fact]
    public void Property48_HistoryStore_RoundTrip_Dedupe_Ordering_Delete_And_Reopen()
    {
        var dbPath = Path.Combine(_tempDir, "history.db");
        var clock = new FakeClock();
        var peer = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x11, 16).ToArray()));
        var samples = new[]
        {
            "普通中文消息",
            "含\0空字符\0和\r\nCRLF\r单独CR\nLF\t制表符",
            "   前后空白  \u3000\u00A0",
            "\uFEFF带BOM与表情👨‍👩‍👧‍👦🎉",
        };

        var msgIds = new List<MessageId>();
        using (var db = new SqliteDatabase(dbPath, clock))
        {
            Assert.True(db.IsHealthy);
            var history = new SqliteHistoryStore(db);
            var tasks = new SqliteTaskStore(db);

            for (var i = 0; i < samples.Length; i++)
            {
                var mid = new MessageId(Bytes16.Of(Enumerable.Repeat((byte)(i + 1), 16).ToArray()));
                msgIds.Add(mid);
                var rec = new TextRecord(0, peer, "Pixel 9", mid, Direction.Receive, Bytes.Of(StrictUtf8.Encode(samples[i])), 1000 + i, new RecordTime(2000 + i, 480), TextStatus.Received);
                Assert.IsType<StoreResult.Ok>(history.AppendText(rec));
                // 重复消息去重（11.8）
                Assert.IsType<StoreResult.Duplicate>(history.AppendText(rec));
            }

            // 更新状态（20.7）
            Assert.IsType<StoreResult.Ok>(history.UpdateTextStatus(msgIds[0], peer, TextStatus.Delivered));

            // 写入任务与两个文件
            var tid = new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0xAA, 16).ToArray()));
            var f0 = new TransferFile(tid, 0, 0, "a.txt", 100, "text/plain", null, FileState.Completed, 100, FinalName: "a.txt", FullPath: @"C:\a.txt", StoredRef: new StoredFileRef(@"C:\a.txt"));
            var f1 = new TransferFile(tid, 1, 0, "b.bin", 200, "application/octet-stream", null, FileState.Completed, 200, FinalName: "b.bin", FullPath: @"C:\b.bin", StoredRef: new StoredFileRef(@"C:\b.bin"));
            var task = new TransferTask(tid, peer, "Pixel 9", Direction.Receive, TaskState.Completed, null, DirRef.Default.Instance, new RecordTime(3000, 480), 3001, new ValueList<TransferFile>([f0, f1]));
            Assert.IsType<StoreResult.Ok>(tasks.Save(task));

            // 删除第一个文件记录，任务行仍保留；删除第二个后任务行一并移除
            Assert.IsType<StoreResult.Ok>(history.DeleteFileRecord(tid, 0));
            Assert.NotNull(tasks.Get(tid));
            Assert.IsType<StoreResult.Ok>(history.DeleteFileRecord(tid, 1));
            Assert.Null(tasks.Get(tid));
        }

        // 重新打开数据库验证无损往返与顺序
        using (var db2 = new SqliteDatabase(dbPath, clock))
        {
            var history = new SqliteHistoryStore(db2);
            var ok = Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List());
            Assert.Equal(samples.Length, ok.Items.Count);
            for (var i = 0; i < samples.Length; i++)
            {
                var tr = Assert.IsType<HistoryRecord.Text>(ok.Items[i]).Record;
                Assert.Equal(samples[i], StrictUtf8.Decode(tr.TextUtf8.Span));
                Assert.Equal(i == 0 ? TextStatus.Delivered : TextStatus.Received, tr.Status);
            }

            // ClearAll 后列表为空，迟到的 UpdateTextStatus 不会重新创建
            Assert.IsType<StoreResult.Ok>(history.ClearAll());
            Assert.IsType<StoreResult.Ok>(history.UpdateTextStatus(msgIds[0], peer, TextStatus.Delivered));
            Assert.Empty(Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List()).Items);
        }
    }

    [Fact]
    public void DeletePeerRecords_removes_only_that_peer_and_RecentForPeer_keeps_finished_tasks()
    {
        using var db = new SqliteDatabase(Path.Combine(_tempDir, "peer.db"), new FakeClock());
        var history = new SqliteHistoryStore(db);
        var tasks = new SqliteTaskStore(db);
        var peerA = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x01, 16).ToArray()));
        var peerB = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x02, 16).ToArray()));

        TextRecord Text(DeviceId peer, byte b) =>
            new(0, peer, "p", new MessageId(Bytes16.Of(Enumerable.Repeat(b, 16).ToArray())), Direction.Send, Bytes.Of(StrictUtf8.Encode("hi")), 1, new RecordTime(1, 0), TextStatus.Delivered);

        TransferTask Task(DeviceId peer, byte b, long at)
        {
            var tid = new TransferId(Bytes16.Of(Enumerable.Repeat(b, 16).ToArray()));
            var f = new TransferFile(tid, 0, 0, $"f{b}.bin", 8, "application/octet-stream", null, FileState.Completed, 8);
            return new TransferTask(tid, peer, "p", Direction.Receive, TaskState.Completed, null, DirRef.Default.Instance, new RecordTime(at, 0), at, new ValueList<TransferFile>([f]));
        }

        Assert.IsType<StoreResult.Ok>(history.AppendText(Text(peerA, 10)));
        Assert.IsType<StoreResult.Ok>(history.AppendText(Text(peerB, 11)));
        var a1 = Task(peerA, 20, 100);
        var a2 = Task(peerA, 21, 200);
        var b1 = Task(peerB, 22, 150);
        foreach (var t in new[] { a1, a2, b1 })
        {
            Assert.IsType<StoreResult.Ok>(tasks.Save(t));
        }

        // 已结束的任务也能按对端取出，按记录时间升序，limit 取最近的
        Assert.Equal([a1.TransferId, a2.TransferId], tasks.RecentForPeer(peerA, 10).Select(t => t.TransferId).ToArray());
        Assert.Equal([a2.TransferId], tasks.RecentForPeer(peerA, 1).Select(t => t.TransferId).ToArray());
        Assert.Single(tasks.RecentForPeer(peerA, 10)[0].Files);

        Assert.IsType<StoreResult.Ok>(history.DeletePeerRecords(peerA));
        Assert.Empty(tasks.RecentForPeer(peerA, 10));
        var left = Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List()).Items;
        Assert.Equal(2, left.Count);
        Assert.All(left, r => Assert.Equal(peerB, r switch
        {
            HistoryRecord.Text t => t.Record.Peer,
            HistoryRecord.File f => f.Record.Peer,
            _ => default,
        }));
        Assert.NotNull(tasks.Get(b1.TransferId));
    }

    // Feature: lan-file-transfer, Property 49: 信任列表存储
    // Validates: Requirements 9.1, 9.3, 9.9
    [Fact]
    public void Property49_TrustStore_Supports120Devices_Upsert_Delete_And_Reopen()
    {
        var dbPath = Path.Combine(_tempDir, "trust.db");
        var clock = new FakeClock();
        var ids = new List<DeviceId>();

        using (var db = new SqliteDatabase(dbPath, clock))
        {
            var trust = new SqliteTrustStore(db);
            for (var i = 0; i < 120; i++)
            {
                var raw = new byte[16];
                raw[0] = (byte)i;
                raw[15] = 0x5A;
                var id = new DeviceId(Bytes16.Of(raw));
                ids.Add(id);
                var type = (i % 3) switch { 0 => DeviceType.Android, 1 => DeviceType.Windows, _ => DeviceType.Ios };
                var pk = Bytes.Of(Enumerable.Repeat((byte)(i + 1), 32).ToArray());
                Assert.IsType<StoreResult.Ok>(trust.Upsert(new TrustedDevice(id, $"设备 {i}", type, pk, AutoAccept: i % 2 == 0, PairedAtUtcMs: 1000 + i)));
            }

            Assert.Equal(120, trust.All().Count);
            // 整条替换（9.9）
            var updatedPk = Bytes.Of(Enumerable.Repeat((byte)0xEE, 32).ToArray());
            Assert.IsType<StoreResult.Ok>(trust.Upsert(new TrustedDevice(ids[0], "新名称", DeviceType.Ios, updatedPk, AutoAccept: false, PairedAtUtcMs: 9999)));
            Assert.Equal(120, trust.All().Count);
            var d0 = trust.Get(ids[0])!;
            Assert.Equal("新名称", d0.DisplayName);
            Assert.Equal(DeviceType.Ios, d0.DeviceType);
            Assert.False(d0.AutoAccept);

            // 删除同时清除自动接收设置（9.3）
            Assert.IsType<StoreResult.Ok>(trust.Delete(ids[1]));
            Assert.Null(trust.Get(ids[1]));
            Assert.Equal(119, trust.All().Count);
        }

        using (var db2 = new SqliteDatabase(dbPath, clock))
        {
            var trust = new SqliteTrustStore(db2);
            Assert.Equal(119, trust.All().Count);
            Assert.Equal("新名称", trust.Get(ids[0])!.DisplayName);
            Assert.Null(trust.Get(ids[1]));
        }
    }

    [Fact]
    public void Database_refuses_downgrade_without_modifying_file()
    {
        var dbPath = Path.Combine(_tempDir, "future.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99;";
            cmd.ExecuteNonQuery();
        }

        using var db = new SqliteDatabase(dbPath, new FakeClock());
        Assert.False(db.IsHealthy);
        var history = new SqliteHistoryStore(db);
        Assert.IsType<ListResult<HistoryRecord>.Failed>(history.List());
    }

    // Feature: lan-file-transfer, Property 50: Windows 剪贴板读回
    // Validates: Requirements 13.3, 13.10
    [PbtProperty(1000)]
    public void Property50_WindowsClipboardReadbackSelection(UnicodeText first, UnicodeText other)
    {
        var s = first.Value;
        var nul = s.IndexOf('\0');
        var cf = nul >= 0 ? s[..nul] : s;
        // 当 CF_UNICODETEXT 与私有格式在第一个 NUL 前一致时，还原完整原文（含 NUL 之后）
        Assert.Equal(s, Win32Clipboard.SelectReadbackText(cf, s));
        // 当外部程序覆盖了 CF_UNICODETEXT（不再匹配私有格式前缀）时，以 CF_UNICODETEXT 为准
        var extCf = other.Value + "_ext";
        if (!string.Equals(cf, extCf, StringComparison.Ordinal))
        {
            Assert.Equal(extCf, Win32Clipboard.SelectReadbackText(extCf, s));
        }
    }

    [Fact]
    public void DpapiIdentityStore_round_trips_and_resets_on_corruption()
    {
        var settings = new JsonSettingsStore(Path.Combine(_tempDir, "settings.json"));
        var idPath = Path.Combine(_tempDir, "identity.bin");
        var rng = new SeededRng(42);

        var store1 = new DpapiIdentityStore(idPath, settings, rng);
        var created = Assert.IsType<IdentityLoad.Created>(store1.LoadOrCreate());
        Assert.IsType<StoreResult.Ok>(store1.SetDisplayName("我的工作站"));

        var store2 = new DpapiIdentityStore(idPath, settings, rng);
        var loaded = Assert.IsType<IdentityLoad.Loaded>(store2.LoadOrCreate());
        Assert.Equal(created.Identity.DeviceId, loaded.Identity.DeviceId);
        Assert.Equal(created.Identity.KeyPair.PublicKey, loaded.Identity.KeyPair.PublicKey);
        Assert.Equal("我的工作站", loaded.Identity.DisplayName);

        // 破坏 identity.bin：应重置身份并保留显示名称
        File.WriteAllBytes(idPath, [1, 2, 3, 4, 5]);
        var store3 = new DpapiIdentityStore(idPath, settings, rng);
        var reset = Assert.IsType<IdentityLoad.ResetCorrupted>(store3.LoadOrCreate());
        Assert.NotEqual(created.Identity.DeviceId, reset.Identity.DeviceId);
        Assert.Equal("我的工作站", reset.Identity.DisplayName);
    }

    [Fact]
    public void DpapiIdentityStore_locked_identity_file_is_not_treated_as_corruption()
    {
        var settings = new JsonSettingsStore(Path.Combine(_tempDir, "settings.json"));
        var idPath = Path.Combine(_tempDir, "identity.bin");
        var created = Assert.IsType<IdentityLoad.Created>(new DpapiIdentityStore(idPath, settings, new SeededRng(1)).LoadOrCreate());
        var original = File.ReadAllBytes(idPath);

        // 杀毒或备份软件独占打开 identity.bin：不能生成新身份覆盖原密钥
        using (new FileStream(idPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var failed = Assert.IsType<IdentityLoad.SaveFailed>(new DpapiIdentityStore(idPath, settings, new SeededRng(2)).LoadOrCreate());
            Assert.False(failed.Corrupted);
        }

        Assert.Equal(original, File.ReadAllBytes(idPath));
        var loaded = Assert.IsType<IdentityLoad.Loaded>(new DpapiIdentityStore(idPath, settings, new SeededRng(3)).LoadOrCreate());
        Assert.Equal(created.Identity.DeviceId, loaded.Identity.DeviceId);
    }

    [Fact]
    public void JsonSettingsStore_locked_file_keeps_defaults_in_memory_and_never_overwrites_it()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        File.WriteAllText(path, """{"display_name": "我的工作站", "auto_copy": true, "theme_mode": "dark"}""");
        var original = File.ReadAllBytes(path);
        JsonSettingsStore store;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store = new JsonSettingsStore(path);
        }

        Assert.False(store.Current().AutoCopy);
        Assert.IsType<StoreResult.Failed>(store.SetTheme(ThemeMode.Light));
        Assert.IsType<StoreResult.Failed>(store.SetDisplayName("默认名称"));
        Assert.Equal(original, File.ReadAllBytes(path));
        var reloaded = new JsonSettingsStore(path);
        Assert.True(reloaded.Current().AutoCopy);
        Assert.Equal("我的工作站", reloaded.GetDisplayName());
    }

    [Fact]
    public void TaskStore_incremental_save_writes_changed_rows_and_keeps_seq_order_across_reopen()
    {
        var dbPath = Path.Combine(_tempDir, "tasks.db");
        var clock = new FakeClock();
        var peer = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x22, 16).ToArray()));
        var tid = new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0xB1, 16).ToArray()));
        var tid2 = new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0xB2, 16).ToArray()));
        TransferFile F(TransferId t, int i, FileState s = FileState.Waiting, long persisted = 0) =>
            new(t, i, 0, $"f{i}.bin", 100, "application/octet-stream", null, s, persisted);
        TransferTask T(TransferId t, TaskState s, params TransferFile[] files) =>
            new(t, peer, "Pixel 9", Direction.Receive, s, null, DirRef.Default.Instance, new RecordTime(1000, 480), 1001, new ValueList<TransferFile>(files));

        using (var db = new SqliteDatabase(dbPath, clock))
        {
            var tasks = new SqliteTaskStore(db);
            var history = new SqliteHistoryStore(db);
            var task = T(tid, TaskState.Running, F(tid, 0), F(tid, 1), F(tid, 2));
            Assert.IsType<StoreResult.Ok>(tasks.Save(task));
            task = task with { Files = new ValueList<TransferFile>([F(tid, 0, FileState.Completed, 100), F(tid, 1, FileState.Transferring, 50), F(tid, 2)]) };
            Assert.IsType<StoreResult.Ok>(tasks.Save(task));

            // 别处删除了一个文件行：之后的保存要重新写入它，而不是按缓存认为它没有变化
            Assert.IsType<StoreResult.Ok>(history.DeleteFileRecord(tid, 2));
            Assert.IsType<StoreResult.Ok>(tasks.Save(task));
            Assert.IsType<StoreResult.Ok>(tasks.Save(T(tid2, TaskState.Running, F(tid2, 0), F(tid2, 1))));
            Assert.IsType<StoreResult.Ok>(tasks.Save(task with { State = TaskState.Completed }));
        }

        using (var db2 = new SqliteDatabase(dbPath, clock))
        {
            var tasks = new SqliteTaskStore(db2);
            var got = tasks.Get(tid)!;
            Assert.Equal(TaskState.Completed, got.State);
            Assert.Equal([FileState.Completed, FileState.Transferring, FileState.Waiting], got.Files.Select(f => f.State).ToArray());
            Assert.Equal([100L, 50L, 0L], got.Files.Select(f => f.Persisted).ToArray());
            var seqs = got.Files.Select(f => f.Seq).Concat(tasks.Get(tid2)!.Files.Select(f => f.Seq)).ToArray();
            Assert.Equal(seqs.Length, seqs.Distinct().Count());
            Assert.Equal([1L, 2L], got.Files.Take(2).Select(f => f.Seq).ToArray()); // 已存在的行保留原 seq
            Assert.True(seqs[2] > 3, $"re-inserted row gets a fresh seq: {seqs[2]}");
            Assert.Equal(seqs[2] + 1, seqs[3]);
        }
    }

    [Fact]
    public void HistoryStore_list_over_the_limit_returns_the_newest_records_in_ascending_order()
    {
        using var db = new SqliteDatabase(Path.Combine(_tempDir, "limit.db"), new FakeClock());
        var history = new SqliteHistoryStore(db);
        var peer = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x33, 16).ToArray()));
        for (var i = 0; i < 5; i++)
        {
            var mid = new MessageId(Bytes16.Of(Enumerable.Repeat((byte)(i + 1), 16).ToArray()));
            Assert.IsType<StoreResult.Ok>(history.AppendText(new TextRecord(0, peer, "P", mid, Direction.Receive, Bytes.Of([(byte)('a' + i)]), 0, new RecordTime(1000 + i, 0), TextStatus.Received)));
        }

        var items = Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List(3)).Items;
        Assert.Equal([1002L, 1003L, 1004L], items.Select(r => r.RecordedAt.UtcMs).ToArray());
    }

    [Fact]
    public void ShellFileLocator_does_not_execute_disguised_received_executables()
    {
        // 普通命名的可执行文件（可信局域网内互传安装包）照常打开；只有用双向控制字符伪装扩展名时才拦截
        Assert.False(ShellFileLocator.IsDisguisedExecutable("setup.exe", ".exe"));
        Assert.False(ShellFileLocator.IsDisguisedExecutable("安装包.msi", ".msi"));
        Assert.False(ShellFileLocator.IsDisguisedExecutable("报告\u202E.pdf", ".pdf"));
        Assert.True(ShellFileLocator.IsDisguisedExecutable("invoice\u202Efdp.exe", ".exe"));
        Assert.True(ShellFileLocator.IsDisguisedExecutable("a\u2067b.lnk", ".lnk"));

        foreach (var ext in new[] { ".exe", ".EXE", ".lnk", ".url", ".ps1", ".js", ".msi", ".scr", ".hta", ".bat", ".cmd", ".com", ".reg", ".appref-ms" })
        {
            Assert.True(ShellFileLocator.IsHighRiskExtension(ext), ext);
        }

        foreach (var ext in new[] { ".pdf", ".txt", ".jpg", ".docx", ".zip" })
        {
            Assert.False(ShellFileLocator.IsHighRiskExtension(ext), ext);
        }

        // 文件名 invoice + U+202E + fdp.exe 显示为 “invoiceexe.pdf”：不打开，按“没有可打开的应用”处理（界面随后提供“在文件夹中显示”）
        var path = Path.Combine(_tempDir, "invoice\u202Efdp.exe");
        File.WriteAllText(path, "not a program");
        var locator = new ShellFileLocator(new FileSystemReceiveStorage(() => [new DirRef.Path(_tempDir)]));
        Assert.Equal(LocateResult.NoHandler, locator.OpenFile(new StoredFileRef(path), "application/pdf"));
    }

    [Fact]
    public void Opening_an_executable_type_asks_first_and_does_not_run_it_when_not_confirmed()
    {
        // 真的运行时会写出 marker：用来确认没有运行
        var marker = Path.Combine(_tempDir, "ran.txt");
        var path = Path.Combine(_tempDir, "setup.cmd");
        File.WriteAllText(path, $"@echo ran> \"{marker}\"\r\n");
        var locator = new ShellFileLocator(new FileSystemReceiveStorage(() => [new DirRef.Path(_tempDir)]));

        // 没有设置确认回调（界面尚未就绪）：按取消处理
        Assert.Equal(LocateResult.Ok, locator.OpenFile(new StoredFileRef(path), "application/x-bat"));

        var asked = new List<string>();
        locator.ConfirmExecutable = p =>
        {
            asked.Add(p);
            return ExecutableOpenChoice.Cancel;
        };
        Assert.Equal(LocateResult.Ok, locator.OpenFile(new StoredFileRef(path), "application/x-bat"));
        Assert.Equal([path], asked);

        // 用双向控制字符伪装扩展名的文件不询问，仍按“没有可打开的应用”处理
        var disguised = Path.Combine(_tempDir, "invoice‮fdp.exe");
        File.WriteAllText(disguised, "not a program");
        Assert.Equal(LocateResult.NoHandler, locator.OpenFile(new StoredFileRef(disguised), "application/pdf"));
        Assert.Single(asked);

        Thread.Sleep(300);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Accept_errors_only_stop_the_accept_loop_when_the_listener_is_closed()
    {
        static System.Net.Sockets.SocketException E(System.Net.Sockets.SocketError e) => new((int)e);
        Assert.Equal(Network.WindowsTransport.AcceptErrorAction.Retry, Network.WindowsTransport.ClassifyAcceptError(E(System.Net.Sockets.SocketError.ConnectionReset), listenerClosed: false));
        Assert.Equal(Network.WindowsTransport.AcceptErrorAction.RetryAfterDelay, Network.WindowsTransport.ClassifyAcceptError(E(System.Net.Sockets.SocketError.NoBufferSpaceAvailable), listenerClosed: false));
        Assert.Equal(Network.WindowsTransport.AcceptErrorAction.RetryAfterDelay, Network.WindowsTransport.ClassifyAcceptError(E(System.Net.Sockets.SocketError.TooManyOpenSockets), listenerClosed: false));
        Assert.Equal(Network.WindowsTransport.AcceptErrorAction.RetryAfterDelay, Network.WindowsTransport.ClassifyAcceptError(new InvalidOperationException(), listenerClosed: false));
        Assert.Equal(Network.WindowsTransport.AcceptErrorAction.Stop, Network.WindowsTransport.ClassifyAcceptError(E(System.Net.Sockets.SocketError.OperationAborted), listenerClosed: false));
        Assert.Equal(Network.WindowsTransport.AcceptErrorAction.Stop, Network.WindowsTransport.ClassifyAcceptError(new ObjectDisposedException("socket"), listenerClosed: false));
        Assert.Equal(Network.WindowsTransport.AcceptErrorAction.Stop, Network.WindowsTransport.ClassifyAcceptError(E(System.Net.Sockets.SocketError.ConnectionReset), listenerClosed: true));
    }

    [Fact]
    public void JsonSettingsStore_persists_theme_and_ignores_unknown_keys()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        File.WriteAllText(path, """{"unknown_key": 123, "auto_copy": true, "theme_mode": "dark"}""");
        var store = new JsonSettingsStore(path);
        Assert.True(store.Current().AutoCopy);
        Assert.Equal(ThemeMode.Dark, store.Theme.Value);

        Assert.IsType<StoreResult.Ok>(store.SetTheme(ThemeMode.Light));
        var reloaded = new JsonSettingsStore(path);
        Assert.Equal(ThemeMode.Light, reloaded.Theme.Value);
    }

    [Fact]
    public void JsonSettingsStore_writes_chinese_as_readable_utf8_without_bom()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        var store = new JsonSettingsStore(path);
        var name = "张三的电脑 😀";
        Assert.IsType<StoreResult.Ok>(store.SetDisplayName(name));

        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var text = new System.Text.UTF8Encoding(false, true).GetString(bytes);

        // 中文按 UTF-8 原样写出（不再是 \u5F20 这类转义）；emoji 等辅助平面字符仍由 System.Text.Json 转义，读回后完全一致
        Assert.Contains("张三的电脑", text);
        Assert.DoesNotContain("\\u5F20", text);
        Assert.Equal(name, new JsonSettingsStore(path).GetDisplayName());
    }

    [Fact]
    public void FileSystemReceiveStorage_commits_without_overwriting_and_handles_case_insensitive_collision()
    {
        var recvDir = Path.Combine(_tempDir, "recv");
        Directory.CreateDirectory(recvDir);
        File.WriteAllText(Path.Combine(recvDir, "Report.TXT"), "existing");

        var storage = new FileSystemReceiveStorage(() => [new DirRef.Path(recvDir)]);
        var dirRef = new DirRef.Path(recvDir);
        var tid = new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0x33, 16).ToArray()));
        var temp = storage.CreateTemp(dirRef, tid, 0);
        var w = Assert.IsType<WriteResult<ITempWriter>.Ok>(storage.OpenAppend(temp, 0)).Value;
        Assert.IsType<IoResult.Ok>(w.Write("new-content"u8));
        Assert.IsType<IoResult.Ok>(w.FlushSync());
        w.Close();

        var committed = Assert.IsType<CommitResult.Ok>(storage.Commit(temp, "report.txt"));
        Assert.Equal("report (1).txt", committed.FinalName);
        Assert.Equal("existing", File.ReadAllText(Path.Combine(recvDir, "Report.TXT")));
        Assert.Equal("new-content", File.ReadAllText(committed.FullPath));
    }
}
