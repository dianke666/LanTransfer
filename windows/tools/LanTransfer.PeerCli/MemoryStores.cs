using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.PeerCli;

// 进程内存储（设计 C5.3、M2）：语义与正式实现一致，进程退出即丢弃。每次场景运行都使用新的身份与空的存储。

internal sealed class MemoryIdentityStore(DeviceIdentity identity) : IIdentityStore
{
    private volatile string _name = identity.DisplayName;

    public IdentityLoad LoadOrCreate() => new IdentityLoad.Created(new DeviceIdentity(identity.DeviceId, identity.KeyPair, _name));

    public string DisplayName() => _name;

    public StoreResult SetDisplayName(string name)
    {
        _name = name;
        return new StoreResult.Ok();
    }
}

internal sealed class MemoryTrustStore : ITrustStore
{
    private readonly Lock _gate = new();
    private readonly OrderedDictionary<DeviceId, TrustedDevice> _devices = new();
    private readonly Subject<Unit> _changes = new();

    public IObservable<Unit> Changes => _changes;

    public IReadOnlyList<TrustedDevice> All()
    {
        lock (_gate)
        {
            return [.. _devices.Values];
        }
    }

    public TrustedDevice? Get(DeviceId id)
    {
        lock (_gate)
        {
            return _devices.GetValueOrDefault(id);
        }
    }

    public StoreResult Upsert(TrustedDevice d) => Write(() => _devices[d.DeviceId] = d);

    public StoreResult Delete(DeviceId id) => Write(() => _devices.Remove(id));

    public StoreResult SetAutoAccept(DeviceId id, bool on) => Write(() => Modify(id, d => d with { AutoAccept = on }));

    public StoreResult UpdateName(DeviceId id, string name) => Write(() => Modify(id, d => d with { DisplayName = name }));

    public StoreResult RecordAddress(DeviceId id, Ipv4 ip, int port) => Write(() => Modify(id, d => d with { LastAddress = ip, LastPort = port }));

    private StoreResult Write(Action block)
    {
        lock (_gate)
        {
            block();
        }

        _changes.OnNext(Unit.Value);
        return new StoreResult.Ok();
    }

    private void Modify(DeviceId id, Func<TrustedDevice, TrustedDevice> f)
    {
        if (_devices.TryGetValue(id, out var d))
        {
            _devices[id] = f(d);
        }
    }
}

/// <summary>HistoryStore 与 TaskStore 共用的数据：文字与文件行共用 seq 计数器（M2）。</summary>
internal sealed class MemoryDatabase
{
    public Lock Gate { get; } = new();

    public long NextSeq { get; set; } = 1;

    public OrderedDictionary<(DeviceId Peer, MessageId Id), TextRecord> Texts { get; } = new();

    public OrderedDictionary<TransferId, TransferTask> Tasks { get; } = new();

    public OrderedDictionary<(DeviceId Peer, TransferId Id), PendingCancel> PendingCancels { get; } = new();

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>已存在的行保留 seq，新行按 index 顺序分配 seq。在 <see cref="Gate"/> 内调用。</summary>
    public ValueList<TransferFile> MergeFiles(IEnumerable<TransferFile> existing, IEnumerable<TransferFile> files)
    {
        var byIndex = existing.ToDictionary(f => f.Index);
        foreach (var f in files.OrderBy(f => f.Index))
        {
            var seq = byIndex.TryGetValue(f.Index, out var old) ? old.Seq : NextSeq++;
            byIndex[f.Index] = f with { Seq = seq };
        }

        return new ValueList<TransferFile>(byIndex.Values.OrderBy(f => f.Index));
    }
}

internal sealed class MemoryHistoryStore(MemoryDatabase db) : IHistoryStore
{
    public TextRecord? FindText(DeviceId peer, MessageId id)
    {
        lock (db.Gate)
        {
            return db.Texts.GetValueOrDefault((peer, id));
        }
    }

    public StoreResult AppendText(TextRecord r)
    {
        lock (db.Gate)
        {
            if (db.Texts.ContainsKey((r.Peer, r.MessageId)))
            {
                return new StoreResult.Duplicate();
            }

            db.Texts[(r.Peer, r.MessageId)] = r with { Seq = db.NextSeq++ };
            return new StoreResult.Ok();
        }
    }

    public StoreResult UpdateTextStatus(MessageId id, DeviceId peer, TextStatus s)
    {
        lock (db.Gate)
        {
            if (db.Texts.TryGetValue((peer, id), out var t))
            {
                db.Texts[(peer, id)] = t with { Status = s };
            }

            return new StoreResult.Ok();
        }
    }

    public StoreResult UpsertFile(FileRecord r)
    {
        lock (db.Gate)
        {
            var id = r.File.TransferId;
            var task = db.Tasks.GetValueOrDefault(id)
                ?? new TransferTask(id, r.Peer, r.PeerName, r.Direction, r.TaskState, r.Interrupt, null, r.RecordedAt, MemoryDatabase.Now(), ValueList<TransferFile>.Empty);
            db.Tasks[id] = task with { Files = db.MergeFiles(task.Files, [r.File]) };
            return new StoreResult.Ok();
        }
    }

    public ListResult<HistoryRecord> List(int limit = 10_000, int textPrefixBytes = int.MaxValue)
    {
        lock (db.Gate)
        {
            var all = new List<HistoryRecord>();
            all.AddRange(db.Texts.Values.Select(t => t.TextUtf8.Length <= textPrefixBytes
                ? new HistoryRecord.Text(t)
                : new HistoryRecord.Text(t with { TextUtf8 = Bytes.Of(t.TextUtf8.Span[..Math.Max(textPrefixBytes, 0)]) }, t.TextUtf8.Length)));
            foreach (var t in db.Tasks.Values)
            {
                all.AddRange(t.Files.Select(f => new HistoryRecord.File(new FileRecord(f, t.Peer, t.PeerName, t.Direction, t.RecordedAt, t.State, t.Interrupt))));
            }

            var items = all.OrderBy(r => r.RecordedAt.UtcMs).ThenBy(r => r.Seq).TakeLast(limit);
            return new ListResult<HistoryRecord>.Ok(new ValueList<HistoryRecord>(items));
        }
    }

    public ListResult<TextHeader> ListTextHeaders(int limit = 10_000)
    {
        lock (db.Gate)
        {
            var newest = db.Texts.Values.OrderBy(t => t.RecordedAt.UtcMs).ThenBy(t => t.Seq).TakeLast(limit);
            return new ListResult<TextHeader>.Ok(new ValueList<TextHeader>(newest.Select(t => new TextHeader(t.Seq, t.Peer, t.Direction, t.Status, t.TextUtf8.Length))));
        }
    }

    public ListResult<TextRecord> LoadTexts(IReadOnlyList<long> seqs)
    {
        lock (db.Gate)
        {
            var wanted = seqs.ToHashSet();
            return new ListResult<TextRecord>.Ok(new ValueList<TextRecord>(db.Texts.Values.Where(t => wanted.Contains(t.Seq)).ToList()));
        }
    }

    public StoreResult Delete(RecordId id)
    {
        lock (db.Gate)
        {
            foreach (var key in db.Texts.Where(kv => kv.Value.Seq == id.Seq).Select(kv => kv.Key).ToList())
            {
                db.Texts.Remove(key);
            }

            return new StoreResult.Ok();
        }
    }

    public StoreResult DeleteFileRecord(TransferId id, int index)
    {
        lock (db.Gate)
        {
            if (db.Tasks.TryGetValue(id, out var t))
            {
                var rest = t.Files.Where(f => f.Index != index).ToList();
                if (rest.Count == 0)
                {
                    db.Tasks.Remove(id);
                }
                else
                {
                    db.Tasks[id] = t with { Files = new ValueList<TransferFile>(rest) };
                }
            }

            return new StoreResult.Ok();
        }
    }

    public StoreResult ClearAll()
    {
        lock (db.Gate)
        {
            db.Texts.Clear();
            db.Tasks.Clear();
            return new StoreResult.Ok();
        }
    }
}

internal sealed class MemoryTaskStore(MemoryDatabase db) : ITaskStore
{
    public StoreResult Save(TransferTask t)
    {
        lock (db.Gate)
        {
            var existing = db.Tasks.TryGetValue(t.TransferId, out var old) ? old.Files : ValueList<TransferFile>.Empty;
            db.Tasks[t.TransferId] = t with { Files = db.MergeFiles(existing, t.Files) };
            return new StoreResult.Ok();
        }
    }

    public TransferTask? Get(TransferId id)
    {
        lock (db.Gate)
        {
            return db.Tasks.GetValueOrDefault(id);
        }
    }

    public IReadOnlyList<TransferTask> Unfinished()
    {
        lock (db.Gate)
        {
            return [.. db.Tasks.Values.Where(t => !t.State.IsTerminal())];
        }
    }

    public StoreResult AddPendingCancel(DeviceId peer, TransferId id)
    {
        lock (db.Gate)
        {
            db.PendingCancels.TryAdd((peer, id), new PendingCancel(peer, id, MemoryDatabase.Now()));
            return new StoreResult.Ok();
        }
    }

    public IReadOnlyList<TransferId> TakePendingCancels(DeviceId peer)
    {
        lock (db.Gate)
        {
            var mine = db.PendingCancels.Values.Where(p => p.Peer == peer).ToList();
            foreach (var p in mine)
            {
                db.PendingCancels.Remove((p.Peer, p.TransferId));
            }

            return [.. mine.Select(p => p.TransferId)];
        }
    }
}

internal sealed class MemorySettingsStore(Settings initial) : ISettingsStore
{
    private readonly ObservableState<Settings> _state = new(initial);

    public IObservableState<Settings> Changes => _state;

    public Settings Current() => _state.Value;

    public StoreResult Update(Func<Settings, Settings> transform)
    {
        _state.Update(transform);
        return new StoreResult.Ok();
    }
}
