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

    [Fact]
    public void AU_L3_open_append_fails_when_the_temp_file_is_shorter_than_the_offset()
    {
        var recvDir = Path.Combine(_tempDir, "recv-short");
        Directory.CreateDirectory(recvDir);
        var storage = new FileSystemReceiveStorage(() => [new DirRef.Path(recvDir)]);
        var temp = storage.CreateTemp(new DirRef.Path(recvDir), new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0x34, 16).ToArray())), 0);
        var w = Assert.IsType<WriteResult<ITempWriter>.Ok>(storage.OpenAppend(temp, 0)).Value;
        Assert.IsType<IoResult.Ok>(w.Write("0123456789"u8));
        w.Close();

        // 续传位置在文件末尾之内：截到 offset 后追加
        var w2 = Assert.IsType<WriteResult<ITempWriter>.Ok>(storage.OpenAppend(temp, 4)).Value;
        Assert.IsType<IoResult.Ok>(w2.Write("xy"u8));
        w2.Close();
        Assert.Equal("0123xy", File.ReadAllText(temp.Value));

        // 文件被外部截短后，offset 超过长度：返回失败，文件不被清空
        Assert.IsType<WriteResult<ITempWriter>.Failed>(storage.OpenAppend(temp, 100));
        Assert.Equal("0123xy", File.ReadAllText(temp.Value));
    }

    [Fact]
    public void AU_L4_types_that_install_apply_settings_or_run_code_need_confirmation()
    {
        foreach (var ext in new[] { ".theme", ".appinstaller", ".msix", ".appx", ".msu", ".ppkg", ".rdp", ".searchConnector-ms", ".website", ".wsb", ".xll", ".xlam", ".py", ".pyw" })
        {
            Assert.True(ShellFileLocator.IsHighRiskExtension(ext), ext);
        }
    }

    [Fact]
    public void RV_L2_disk_images_certificates_and_code_loading_types_need_confirmation()
    {
        // 双击即挂载的镜像、导入证书、加载代码或安装组件的类型（Outlook 一级阻止附件列表及同类）
        foreach (var ext in new[]
                 {
                     ".iso", ".img", ".vhd", ".vhdx", ".der", ".p7b", ".pfx", ".p12", ".sst", ".jnlp", ".mdb", ".mde", ".accde",
                     ".psc1", ".appcontent-ms", ".xbap", ".pyo", ".pyzw", ".vsto", ".vsix", ".ade", ".adp", ".bas", ".hlp", ".ins",
                     ".isp", ".msh", ".ps2", ".shb", ".shs", ".vbp", ".vsmacros", ".webpnp", ".printerexport",
                 })
        {
            Assert.True(ShellFileLocator.IsHighRiskExtension(ext), ext);
        }

        Assert.True(ShellFileLocator.IsHighRiskExtension(".VHDX"));
        Assert.False(ShellFileLocator.IsHighRiskExtension(".pdf"));
        Assert.False(ShellFileLocator.IsHighRiskExtension(".txt"));
    }

    [Fact]
    public void AU_D8_notification_text_drops_characters_xml_does_not_allow()
    {
        Assert.Equal("abc", AppNotificationNotifier.XmlSafe("a\u0001b\u0000c"));
        Assert.Equal("a\tb\nc\r", AppNotificationNotifier.XmlSafe("a\tb\nc\r"));
        Assert.Equal("ab", AppNotificationNotifier.XmlSafe("a\uFFFEb\uFFFF"));
        Assert.Equal("ab", AppNotificationNotifier.XmlSafe("a\uD800b"));
        Assert.Equal("👍中文", AppNotificationNotifier.XmlSafe("👍中文"));
    }

    [Fact]
    public void AU_L9_deleted_text_does_not_remain_in_the_database_or_wal_file()
    {
        var dbPath = Path.Combine(_tempDir, "secure.db");
        using var db = new SqliteDatabase(dbPath, new FakeClock());
        var history = new SqliteHistoryStore(db);
        var peer = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x05, 16).ToArray()));

        TextRecord Text(byte b, string body) =>
            new(0, peer, "p", new MessageId(Bytes16.Of(Enumerable.Repeat(b, 16).ToArray())), Direction.Receive, Bytes.Of(StrictUtf8.Encode(body)), 1, new RecordTime(1, 0), TextStatus.Delivered);

        byte[] OnDisk()
        {
            var all = new List<byte>();
            foreach (var p in new[] { dbPath, dbPath + "-wal" })
            {
                if (File.Exists(p))
                {
                    using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var ms = new MemoryStream();
                    fs.CopyTo(ms);
                    all.AddRange(ms.ToArray());
                }
            }

            return all.ToArray();
        }

        bool Contains(byte[] hay, string marker)
        {
            var needle = System.Text.Encoding.UTF8.GetBytes(marker);
            return hay.AsSpan().IndexOf(needle) >= 0;
        }

        var one = "secret-one-" + Guid.NewGuid().ToString("N");
        var two = "secret-two-" + Guid.NewGuid().ToString("N");
        var kept = "kept-" + Guid.NewGuid().ToString("N");
        Assert.IsType<StoreResult.Ok>(history.AppendText(Text(1, one)));
        Assert.IsType<StoreResult.Ok>(history.AppendText(Text(2, two)));
        Assert.IsType<StoreResult.Ok>(history.AppendText(Text(3, kept)));
        Assert.True(Contains(OnDisk(), one));

        var items = Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List()).Items;
        var first = items.OfType<HistoryRecord.Text>().Single(t => System.Text.Encoding.UTF8.GetString(t.Record.TextUtf8.Span) == one);
        Assert.IsType<StoreResult.Ok>(history.Delete(new RecordId(first.Record.Seq)));
        var disk = OnDisk();
        Assert.False(Contains(disk, one));
        Assert.True(Contains(disk, two));

        Assert.IsType<StoreResult.Ok>(history.DeletePeerRecords(peer));
        disk = OnDisk();
        Assert.False(Contains(disk, two));
        Assert.False(Contains(disk, kept));
    }

    [Fact]
    public void RV_M3_text_headers_carry_byte_lengths_and_load_texts_reads_bodies_by_seq()
    {
        using var db = new SqliteDatabase(Path.Combine(_tempDir, "headers.db"), new FakeClock());
        var history = new SqliteHistoryStore(db);
        var peer = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x03, 16).ToArray()));
        string[] bodies = ["a", "中文", "\uD83D\uDE00x"];
        for (var i = 0; i < bodies.Length; i++)
        {
            var send = i % 2 == 1;
            var rec = new TextRecord(
                0,
                peer,
                "P",
                new MessageId(Bytes16.Of(Enumerable.Repeat((byte)(50 + i), 16).ToArray())),
                send ? Direction.Send : Direction.Receive,
                Bytes.Of(System.Text.Encoding.UTF8.GetBytes(bodies[i])),
                1_000 + i,
                new RecordTime(1_000 + i, 480),
                send ? TextStatus.Failed : TextStatus.Received);
            Assert.IsType<StoreResult.Ok>(history.AppendText(rec));
        }

        var all = Assert.IsType<ListResult<TextHeader>.Ok>(history.ListTextHeaders(10)).Items;
        Assert.Equal([1L, 6L, 5L], all.Select(h => h.ByteLength));
        Assert.Equal([Direction.Receive, Direction.Send, Direction.Receive], all.Select(h => h.Direction));
        Assert.Equal(TextStatus.Failed, all[1].Status);
        Assert.Equal(peer, all[0].Peer);

        // limit 取最新的若干条，仍按时间升序
        Assert.Equal(all.Skip(1).Select(h => h.Seq), Assert.IsType<ListResult<TextHeader>.Ok>(history.ListTextHeaders(2)).Items.Select(h => h.Seq));

        // 超过 500 个 seq 时分批查询；不存在的 seq 跳过
        var seqs = all.Select(h => h.Seq).Concat(Enumerable.Range(1_000_000, 600).Select(i => (long)i)).ToList();
        var loaded = Assert.IsType<ListResult<TextRecord>.Ok>(history.LoadTexts(seqs)).Items;
        Assert.Equal(bodies.Order(StringComparer.Ordinal), loaded.Select(r => System.Text.Encoding.UTF8.GetString(r.TextUtf8.Span)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RV_M4_history_list_with_a_text_prefix_returns_only_the_prefix_and_the_full_length()
    {
        using var db = new SqliteDatabase(Path.Combine(_tempDir, "prefix.db"), new FakeClock());
        var history = new SqliteHistoryStore(db);
        var peer = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x04, 16).ToArray()));
        var big = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("中", 100_000)));
        var small = System.Text.Encoding.UTF8.GetBytes("短");
        TextRecord Rec(int i, byte[] body) =>
            new(0, peer, "P", new MessageId(Bytes16.Of(Enumerable.Repeat((byte)(60 + i), 16).ToArray())), Direction.Receive, Bytes.Of(body), 1_000 + i, new RecordTime(1_000 + i, 480), TextStatus.Received);
        Assert.IsType<StoreResult.Ok>(history.AppendText(Rec(0, big)));
        Assert.IsType<StoreResult.Ok>(history.AppendText(Rec(1, small)));

        // 传输记录页：正文只返回前 1024 个字节，另给出完整长度
        var texts = Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List(10_000, 1024)).Items.OfType<HistoryRecord.Text>().ToList();
        Assert.Equal(1024, texts[0].Record.TextUtf8.Length);
        Assert.Equal(big.Length, texts[0].TruncatedFrom);
        Assert.True(texts[0].Record.TextUtf8.Span.SequenceEqual(big.AsSpan(0, 1024)));
        Assert.Null(texts[1].TruncatedFrom);
        Assert.True(texts[1].Record.TextUtf8.Span.SequenceEqual(small));

        // 默认仍返回完整正文
        var full = Assert.IsType<ListResult<HistoryRecord>.Ok>(history.List()).Items.OfType<HistoryRecord.Text>().ToList();
        Assert.Equal(big.Length, full[0].Record.TextUtf8.Length);
        Assert.Null(full[0].TruncatedFrom);
    }

    [Fact]
    public void AU_L7_temp_folder_that_is_a_junction_is_neither_written_listed_nor_cleaned()
    {
        var recvDir = Path.Combine(_tempDir, "recv-junction");
        var outside = Path.Combine(_tempDir, "outside");
        Directory.CreateDirectory(recvDir);
        Directory.CreateDirectory(outside);
        var tid = new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0x47, 16).ToArray()));
        var victim = Path.Combine(outside, $"{tid.Value.ToHex()}-0.part");
        File.WriteAllText(victim, "keep");

        // 其他用户把 .lantransfer-tmp 换成指向接收目录外的目录联接（mklink /J 不需要管理员权限）
        var link = Path.Combine(recvDir, FileSystemReceiveStorage.TempFolderName);
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
               {
                   UseShellExecute = false,
                   CreateNoWindow = true,
                   RedirectStandardOutput = true,
               })!)
        {
            p.WaitForExit(10_000);
        }

        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "目录联接未建立");

        var storage = new FileSystemReceiveStorage(() => [new DirRef.Path(recvDir)]);
        var temp = storage.CreateTemp(new DirRef.Path(recvDir), tid, 0);
        Assert.IsType<WriteResult<ITempWriter>.Failed>(storage.OpenAppend(temp, 0));
        Assert.IsType<ReadResult<IChunkReader>.Failed>(storage.OpenRead(temp));
        Assert.IsType<CommitResult.Failed>(storage.Commit(temp, "a.txt"));
        Assert.Empty(storage.ListTemps());
        Assert.False(storage.Delete(temp));
        Assert.Equal("keep", File.ReadAllText(victim));
        Assert.False(File.Exists(Path.Combine(recvDir, "a.txt")));

        Directory.Delete(link);
    }

    [Fact]
    public void RV_D11_only_name_surrogate_reparse_points_count_as_links_cloud_placeholders_do_not()
    {
        // 目录联接、符号链接、WSL 符号链接：名称代理，按链接处理
        Assert.True(FileSystemReceiveStorage.IsNameSurrogate(0xA0000003));
        Assert.True(FileSystemReceiveStorage.IsNameSurrogate(0xA000000C));
        Assert.True(FileSystemReceiveStorage.IsNameSurrogate(0xA000001D));

        // OneDrive 等云文件占位符（IO_REPARSE_TAG_CLOUD、CLOUD_1–F）、重复数据删除、应用执行别名：不是链接
        foreach (var tag in new uint[] { 0x9000001A, 0x9000101A, 0x9000F01A, 0x80000013, 0x8000001B })
        {
            Assert.False(FileSystemReceiveStorage.IsNameSurrogate(tag), tag.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
        }

        // 从文件系统读到的标记：目录联接为 IO_REPARSE_TAG_MOUNT_POINT
        var target = Path.Combine(_tempDir, "tag-target");
        var link = Path.Combine(_tempDir, "tag-link");
        Directory.CreateDirectory(target);
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
               {
                   UseShellExecute = false,
                   CreateNoWindow = true,
                   RedirectStandardOutput = true,
               })!)
        {
            p.WaitForExit(10_000);
        }

        Assert.Equal(0xA0000003u, FileSystemReceiveStorage.ReparseTagOf(link));
        Assert.True(FileSystemReceiveStorage.IsRedirectedTemp(Path.Combine(link, "x.part")));
        Assert.False(FileSystemReceiveStorage.IsRedirectedTemp(Path.Combine(target, "x.part")));
        Directory.Delete(link);
    }

    [Fact]
    public void RV_D12_paths_over_max_path_are_given_to_the_shell_as_short_paths()
    {
        Assert.Equal(@"C:\a\b.txt", ShellFileLocator.ShellPath(@"C:\a\b.txt"));

        // AU-D6 之后能收下这样的文件：完整路径超过 260 个字符
        var dir = Path.Combine(_tempDir, "recv-shell-long");
        Directory.CreateDirectory(dir);
        var name = new string('长', 246) + ".txt";
        var full = Path.Combine(dir, name);
        File.WriteAllText(FileSystemReceiveStorage.ExtendedPath(full), "x");
        Assert.True(full.Length >= ShellFileLocator.ShellMaxPath);

        var shell = ShellFileLocator.ShellPath(full);
        if (shell is null)
        {
            // 卷上关闭了 8.3 短名称：没有可用的短路径，调用方按“没有可打开的应用 / 打开所在文件夹”处理
            Assert.Null(shell);
            return;
        }

        Assert.True(shell.Length < ShellFileLocator.ShellMaxPath, shell);
        Assert.False(shell.StartsWith(@"\\?\", StringComparison.Ordinal), shell);
        Assert.Equal("x", File.ReadAllText(shell));
    }

    [Fact]
    public void RC_19_firewall_rules_cover_the_domain_profile_and_group_policy_overrides_are_flagged()
    {
        const string exe = @"C:\Program Files\LanTransfer\LanTransfer.exe";
        var all = FirewallManager.TargetProfiles;
        Assert.Equal(FirewallManager.NetFwProfileDomain, all & FirewallManager.NetFwProfileDomain);
        FirewallRuleInfo Rule(string name, int proto, int profiles) => new(name, FirewallManager.RuleGroup, exe, true, 1, 1, proto, profiles);
        var tcp = Rule(FirewallManager.TcpRuleName, 6, all);
        var udp = Rule(FirewallManager.UdpRuleName, 17, all);
        Assert.Equal(FirewallStatus.Ok, FirewallManager.Evaluate([tcp, udp], all, exe, []));

        // 只覆盖专用 + 公用的旧规则：域配置文件启用时需要修复
        var privatePublic = FirewallManager.NetFwProfilePrivate | FirewallManager.NetFwProfilePublic;
        Assert.Equal(FirewallStatus.NeedsRepair, FirewallManager.Evaluate([tcp with { Profiles = privatePublic }, udp with { Profiles = privatePublic }], all, exe, []));

        // 组策略不合并本地规则（1）或阻止全部入站（2）
        Assert.Equal(FirewallStatus.NeedsRepair, FirewallManager.Evaluate([tcp, udp], all, exe, [], localPolicyModifyState: 1));
        Assert.Equal(FirewallStatus.NeedsRepair, FirewallManager.Evaluate([tcp, udp], all, exe, [], localPolicyModifyState: 2));
    }

    [Fact]
    public void RC_10_clipboard_writes_are_marked_to_stay_out_of_history_and_cloud_sync()
    {
        Assert.Equal(["CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"], Win32Clipboard.SensitiveFormatNames);
        var marks = Win32Clipboard.SensitiveMarks();
        Assert.Equal(2, marks.Count);
        Assert.All(marks, m =>
        {
            Assert.True(m.Format >= 0xC000, "注册格式的 ID 从 0xC000 起");
            Assert.Equal(new byte[4], m.Data);
        });
    }

    [Fact]
    public void RC_8_vpn_adapters_are_excluded_virtual_switches_are_not()
    {
        Assert.True(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("本地连接 4", "TAP-Windows Adapter V9"));
        Assert.True(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("OpenVPN Data Channel Offload", "OpenVPN Data Channel Offload"));
        Assert.True(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("wg0", "WireGuard Tunnel"));
        Assert.True(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("ZeroTier One [8056c2e21c000001]", "ZeroTier Virtual Port"));
        Assert.True(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("Tailscale", "Tailscale Tunnel"));
        Assert.True(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("以太网 2", "Wintun Userspace Tunnel"));
        Assert.False(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("WLAN", "Intel(R) Wireless-AC 9462"));
        Assert.False(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("以太网", "Realtek PCIe GbE Family Controller"));
        Assert.False(LanTransfer.Platform.Windows.Network.WindowsNetworkMonitor.IsVpnAdapter("vEthernet (External)", "Hyper-V Virtual Ethernet Adapter"));
    }

    [Fact]
    public void RC_3_a_short_path_whose_extension_differs_is_not_opened()
    {
        // 8.3 短名称只保留扩展名的前 3 个字符：.batx 的短路径是 .BAT，交给外壳会按批处理运行，且绕过打开前的确认
        var dir = Path.Combine(_tempDir, "recv-short-ext");
        Directory.CreateDirectory(dir);
        var full = Path.Combine(dir, new string('a', 250) + ".batx");
        File.WriteAllText(FileSystemReceiveStorage.ExtendedPath(full), string.Empty);
        var shell = ShellFileLocator.ShellPath(full);
        if (shell is null)
        {
            return; // 卷上关闭了 8.3 短名称
        }

        Assert.Equal(".BAT", Path.GetExtension(shell), ignoreCase: true);
        var storage = new FileSystemReceiveStorage(() => [new DirRef.Path(dir)]);
        var asked = 0;
        string? opened = null;
        var locator = new ShellFileLocator(storage)
        {
            ConfirmExecutable = _ => { asked++; return ExecutableOpenChoice.Open; },
            ShellOpenOverride = p => { opened = p; return LocateResult.Ok; },
        };
        Assert.Equal(LocateResult.NoHandler, locator.OpenFile(new StoredFileRef(full), "application/octet-stream"));
        Assert.Equal(0, asked);
        Assert.Null(opened);

        // 扩展名相同（.pdf）时照常用短路径打开
        var pdf = Path.Combine(dir, new string('b', 250) + ".pdf");
        File.WriteAllText(FileSystemReceiveStorage.ExtendedPath(pdf), string.Empty);
        Assert.Equal(LocateResult.Ok, locator.OpenFile(new StoredFileRef(pdf), "application/pdf"));
        Assert.NotNull(opened);
        Assert.True(opened.Length < ShellFileLocator.ShellMaxPath);
    }

    [Fact]
    public void AU_D6_commit_works_when_the_full_path_exceeds_260_characters()
    {
        Assert.Equal(@"\\?\C:\a\b.txt", FileSystemReceiveStorage.ExtendedPath(@"C:\a\b.txt"));
        Assert.Equal(@"\\?\UNC\srv\share\b.txt", FileSystemReceiveStorage.ExtendedPath(@"\\srv\share\b.txt"));
        Assert.Equal(@"\\?\C:\a\b.txt", FileSystemReceiveStorage.ExtendedPath(@"\\?\C:\a\b.txt"));

        // 接收目录本身已很长、留给名称的字符太少时不截短（RC-3），按原名保存
        var recvDir = Path.Combine(_tempDir, new string('d', 120), new string('e', 120), "recv-long");
        Directory.CreateDirectory(recvDir);
        Assert.Null(FileSystemReceiveStorage.NameBudget(recvDir));
        var storage = new FileSystemReceiveStorage(() => [new DirRef.Path(recvDir)]);
        var temp = storage.CreateTemp(new DirRef.Path(recvDir), new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0x36, 16).ToArray())), 0);
        var w = Assert.IsType<WriteResult<ITempWriter>.Ok>(storage.OpenAppend(temp, 0)).Value;
        Assert.IsType<IoResult.Ok>(w.Write("long"u8));
        w.Close();

        // 名称 250 个字符（未超过单个文件名 255 的上限），加上目录后完整路径超过 260
        var name = new string('长', 246) + ".txt";
        Assert.True(Path.Combine(recvDir, name).Length > 260);
        var ok = Assert.IsType<CommitResult.Ok>(storage.Commit(temp, name));
        Assert.Equal(name, ok.FinalName);
        Assert.Equal("long", File.ReadAllText(Path.Combine(recvDir, name)));

        // 重名时同样能追加序号
        var temp2 = storage.CreateTemp(new DirRef.Path(recvDir), new TransferId(Bytes16.Of(Enumerable.Repeat((byte)0x37, 16).ToArray())), 0);
        var w2 = Assert.IsType<WriteResult<ITempWriter>.Ok>(storage.OpenAppend(temp2, 0)).Value;
        Assert.IsType<IoResult.Ok>(w2.Write("two"u8));
        w2.Close();
        var ok2 = Assert.IsType<CommitResult.Ok>(storage.Commit(temp2, name));
        Assert.NotEqual(name, ok2.FinalName);
        Assert.Equal("two", File.ReadAllText(Path.Combine(recvDir, ok2.FinalName)));
    }

    [Fact]
    public void RC_3_long_names_are_shortened_so_the_full_path_stays_within_259_characters()
    {
        var recvDir = Path.Combine(_tempDir, "recv-fit");
        Directory.CreateDirectory(recvDir);
        var dir = new DirRef.Path(recvDir);
        var storage = new FileSystemReceiveStorage(() => [dir]);

        TempRef Temp(byte b, string content)
        {
            var t = storage.CreateTemp(dir, new TransferId(Bytes16.Of(Enumerable.Repeat(b, 16).ToArray())), 0);
            var w = Assert.IsType<WriteResult<ITempWriter>.Ok>(storage.OpenAppend(t, 0)).Value;
            Assert.IsType<IoResult.Ok>(w.Write(System.Text.Encoding.UTF8.GetBytes(content)));
            w.Close();
            return t;
        }

        var name = new string('长', 246) + ".docx";
        Assert.True(Path.Combine(recvDir, name).Length > FileSystemReceiveStorage.MaxFullPath);

        var ok = Assert.IsType<CommitResult.Ok>(storage.Commit(Temp(0x61, "one"), name));
        Assert.True(ok.FullPath.Length <= FileSystemReceiveStorage.MaxFullPath, ok.FullPath);
        Assert.EndsWith(".docx", ok.FinalName, StringComparison.Ordinal);
        Assert.StartsWith("长长长", ok.FinalName, StringComparison.Ordinal);
        Assert.Equal("one", File.ReadAllText(Path.Combine(recvDir, ok.FinalName)));

        // 重名时加序号后同样不超过上限
        var ok2 = Assert.IsType<CommitResult.Ok>(storage.Commit(Temp(0x62, "two"), name));
        Assert.NotEqual(ok.FinalName, ok2.FinalName);
        Assert.EndsWith(" (1).docx", ok2.FinalName, StringComparison.Ordinal);
        Assert.True(ok2.FullPath.Length <= FileSystemReceiveStorage.MaxFullPath, ok2.FullPath);

        // 名称不超限时不变；截短后成为保留名时加前缀
        Assert.Equal("a.txt", NameCollisionResolver.Fit("a.txt", FsProfile.Windows, 40));
        Assert.Equal("_nu.txt", NameCollisionResolver.Fit("null_pointer.txt", FsProfile.Windows, 7));
    }

    [Fact]
    public void AU_D9_notification_arguments_parse_to_the_same_action_for_launch_and_running_activation()
    {
        Assert.Equal(new NotificationAction("open_file", null, "ab", 3), AppNotificationNotifier.ActionOf("action=open_file&id=ab&idx=3"));
        Assert.Equal(new NotificationAction("copy_text", "p1", "m1", null), AppNotificationNotifier.ActionOf("action=copy_text&peer=p1&id=m1"));
        Assert.Null(AppNotificationNotifier.ActionOf("peer=p1"));
        Assert.Null(AppNotificationNotifier.ActionOf(string.Empty));
    }

    [Fact]
    public void AU_D17_commit_as_uses_the_exact_name_never_overwrites_and_find_committed_locates_it()
    {
        var recvDir = Path.Combine(_tempDir, "recv-commit-as");
        Directory.CreateDirectory(recvDir);
        var dir = new DirRef.Path(recvDir);
        var storage = new FileSystemReceiveStorage(() => [dir]);

        TempRef Temp(byte b, string content)
        {
            var t = storage.CreateTemp(dir, new TransferId(Bytes16.Of(Enumerable.Repeat(b, 16).ToArray())), 0);
            var w = Assert.IsType<WriteResult<ITempWriter>.Ok>(storage.OpenAppend(t, 0)).Value;
            Assert.IsType<IoResult.Ok>(w.Write(System.Text.Encoding.UTF8.GetBytes(content)));
            w.Close();
            return t;
        }

        File.WriteAllText(Path.Combine(recvDir, "taken.txt"), "old");
        var t1 = Temp(0x41, "new");
        Assert.IsType<CommitResult.NameTaken>(storage.CommitAs(t1, "taken.txt"));
        Assert.Equal("old", File.ReadAllText(Path.Combine(recvDir, "taken.txt")));
        Assert.True(File.Exists(t1.Value));

        var ok = Assert.IsType<CommitResult.Ok>(storage.CommitAs(t1, "exact.txt"));
        Assert.Equal("exact.txt", ok.FinalName);
        Assert.False(File.Exists(t1.Value));

        var found = storage.FindCommitted(dir, "exact.txt");
        Assert.NotNull(found);
        Assert.Equal(3, found.Length);
        Assert.Equal(ok.StoredRef, found.Result.StoredRef);
        Assert.Null(storage.FindCommitted(dir, "missing.txt"));
    }

    /// <summary>可控的通知平台：按需让注册或显示抛出异常，记录显示过的通知。</summary>
    private sealed class FakeNotificationPlatform : INotificationPlatform
    {
        public bool FailRegister { get; init; }

        public bool FailShow { get; set; }

        public List<string> Shown { get; } = [];

        public Action<string>? OnInvoked { get; private set; }

        public void Register(string displayName, Action<string> onInvoked)
        {
            if (FailRegister)
            {
                // 与 WindowsAppSDK 缺少资源文件时相同的错误（0x8007007E）
                throw new System.Runtime.InteropServices.COMException("Unable to load resource dll.", unchecked((int)0x8007007E));
            }

            OnInvoked = onInvoked;
        }

        public void Unregister()
        {
        }

        public bool IsEnabled() => true;

        public void Show(string xml, string tag, string group)
        {
            if (FailShow)
            {
                throw new InvalidOperationException("show failed");
            }

            Shown.Add(xml);
        }

        public void Remove(string tag, string group)
        {
        }

        public string? LaunchArgument() => null;
    }

    [Fact]
    public void RC_1_registration_failure_still_shows_notifications_and_a_show_failure_turns_the_banner_on()
    {
        var logPath = Path.Combine(_tempDir, "logs", "app.log");
        var log = new RollingFileLog(logPath);
        var peer = new DeviceId(Bytes16.Of(Enumerable.Repeat((byte)0x51, 16).ToArray()));
        NotifyKey Key(byte b) => new NotifyKey.Text(peer, new MessageId(Bytes16.Of(Enumerable.Repeat(b, 16).ToArray())));

        // 注册激活失败：通知照常显示，“已开启”保持为 true，失败写入日志
        var platform = new FakeNotificationPlatform { FailRegister = true };
        var notifier = new AppNotificationNotifier(platform, _ => { }, null, log);
        notifier.Text(Key(1), "电脑", "你好");
        Assert.Single(platform.Shown);
        Assert.True(notifier.Enabled.Value);
        Assert.Contains("注册通知激活失败", File.ReadAllText(logPath));

        // 显示失败：“已开启”变为 false（界面显示横幅），之后不再尝试
        platform.FailShow = true;
        notifier.Text(Key(2), "电脑", "第二条");
        Assert.False(notifier.Enabled.Value);
        platform.FailShow = false;
        notifier.Text(Key(3), "电脑", "第三条");
        notifier.RefreshEnabled();
        Assert.Single(platform.Shown);
        Assert.False(notifier.Enabled.Value);
        Assert.Contains("显示系统通知失败", File.ReadAllText(logPath));

        // 注册成功时点击回调照常转为操作
        var ok = new FakeNotificationPlatform();
        NotificationAction? got = null;
        _ = new AppNotificationNotifier(ok, a => got = a, null, log);
        ok.OnInvoked!("action=open_peer&peer=ab");
        Assert.Equal(new NotificationAction("open_peer", "ab", null, null), got);
    }
}
