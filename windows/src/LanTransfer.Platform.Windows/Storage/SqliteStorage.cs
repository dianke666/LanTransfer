using System.Globalization;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;
using Microsoft.Data.Sqlite;

namespace LanTransfer.Platform.Windows.Storage;

/// <summary>
/// Windows SQLite 数据库宿主（设计 M2、任务 21.2）：WAL 模式、user_version = 1，不降级不删库。
/// 所有写操作由单一锁串行执行，与 Android Room 端保持完全一致的表结构与事务语义。
/// </summary>
public sealed class SqliteDatabase : IDisposable
{
    public const int CurrentVersion = 1;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS schema_meta (key TEXT NOT NULL PRIMARY KEY, value INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS trusted_device (
          device_id BLOB NOT NULL PRIMARY KEY,
          display_name TEXT NOT NULL, device_type INTEGER NOT NULL,
          public_key BLOB NOT NULL,
          auto_accept INTEGER NOT NULL DEFAULT 0,
          paired_at INTEGER NOT NULL,
          last_ip INTEGER, last_port INTEGER);
        CREATE TABLE IF NOT EXISTS text_message (
          seq INTEGER NOT NULL PRIMARY KEY,
          peer_id BLOB NOT NULL, message_id BLOB NOT NULL,
          direction INTEGER NOT NULL, peer_name TEXT NOT NULL,
          text_utf8 BLOB NOT NULL,
          sent_at INTEGER NOT NULL,
          recorded_at INTEGER NOT NULL, recorded_tz INTEGER NOT NULL,
          status INTEGER NOT NULL,
          UNIQUE (peer_id, message_id));
        CREATE INDEX IF NOT EXISTS ix_text_message_order ON text_message (recorded_at, seq);
        CREATE TABLE IF NOT EXISTS transfer_task (
          transfer_id BLOB NOT NULL PRIMARY KEY,
          peer_id BLOB NOT NULL, peer_name TEXT NOT NULL, direction INTEGER NOT NULL,
          state INTEGER NOT NULL,
          interrupt_reason INTEGER, interrupt_detail TEXT,
          receive_dir TEXT,
          recorded_at INTEGER NOT NULL, recorded_tz INTEGER NOT NULL,
          updated_at INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_transfer_task_order ON transfer_task (recorded_at);
        CREATE INDEX IF NOT EXISTS ix_transfer_task_peer_state ON transfer_task (peer_id, state);
        CREATE TABLE IF NOT EXISTS transfer_file (
          transfer_id BLOB NOT NULL, file_index INTEGER NOT NULL, seq INTEGER NOT NULL,
          original_name TEXT NOT NULL, size INTEGER NOT NULL, mime TEXT NOT NULL,
          mtime INTEGER,
          state INTEGER NOT NULL, persisted INTEGER NOT NULL DEFAULT 0,
          sha256 BLOB, source_ref TEXT, temp_ref TEXT,
          started_at TEXT,
          last_write_at INTEGER,
          final_name TEXT, full_path TEXT, stored_ref TEXT,
          PRIMARY KEY (transfer_id, file_index));
        CREATE UNIQUE INDEX IF NOT EXISTS ux_transfer_file_seq ON transfer_file (seq);
        CREATE TABLE IF NOT EXISTS pending_cancel (
          peer_id BLOB NOT NULL, transfer_id BLOB NOT NULL, created_at INTEGER NOT NULL,
          PRIMARY KEY (peer_id, transfer_id));
        """;

    private readonly Lock _writeGate = new();
    private readonly string _connectionString;
    private readonly IClock _clock;
    private SqliteConnection? _writeConn;
    private string? _initError;

    public SqliteDatabase(string dbPath, IClock clock)
    {
        _clock = clock;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        _connectionString = builder.ToString();
        Initialize(dbPath);
    }

    public bool IsHealthy => _initError is null && _writeConn is not null;

    public string? InitError => _initError;

    internal IClock Clock => _clock;

    /// <summary>
    /// 每个未结束任务最近一次成功写入的文件行（file_index → seq 与内容），只在写锁内访问。
    /// SqliteTaskStore.Save 据此只写变化了的文件行；其他修改 transfer_file 的操作必须使对应条目失效。
    /// </summary>
    internal Dictionary<TransferId, Dictionary<int, SavedFileRow>> SavedFiles { get; } = new();

    private void Initialize(string dbPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                // secure_delete：删除的记录用 0 覆盖，原文不留在数据库文件的空闲空间里（AU-L9）
                cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA secure_delete=ON;";
                cmd.ExecuteNonQuery();
            }

            long version;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA user_version;";
                version = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            if (version > CurrentVersion)
            {
                conn.Dispose();
                _initError = $"数据库版本（{version}）高于当前程序支持的版本（{CurrentVersion}）";
                return;
            }

            if (version == 0)
            {
                using var tx = conn.BeginTransaction();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = SchemaSql;
                    cmd.ExecuteNonQuery();
                }

                using (var meta = conn.CreateCommand())
                {
                    meta.Transaction = tx;
                    meta.CommandText = "INSERT OR IGNORE INTO schema_meta (key, value) VALUES ('next_history_seq', 1);";
                    meta.ExecuteNonQuery();
                }

                using (var ver = conn.CreateCommand())
                {
                    ver.Transaction = tx;
                    ver.CommandText = $"PRAGMA user_version = {CurrentVersion};";
                    ver.ExecuteNonQuery();
                }

                tx.Commit();
            }

            _writeConn = conn;
        }
        catch (Exception ex)
        {
            _initError = ex.Message;
        }
    }

    /// <summary>
    /// 删除记录后把 WAL 写回数据库并截断为 0（AU-L9）：WAL 中较早的帧仍带着被删除的原文，
    /// 只开启 secure_delete 去不掉。只有这一个连接，检查点不会被读者挡住；失败时不影响删除本身。
    /// </summary>
    internal static void TruncateWal(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
        }
    }

    internal T WithWrite<T>(Func<SqliteConnection, T> action, Func<string, T> onFail)
    {
        lock (_writeGate)
        {
            if (_initError is not null || _writeConn is null)
            {
                return onFail(_initError ?? "database not open");
            }

            try
            {
                return action(_writeConn);
            }
            catch (Exception ex)
            {
                return onFail(ex.Message);
            }
        }
    }

    internal T WithRead<T>(Func<SqliteConnection, T> action, Func<string, T> onFail)
    {
        lock (_writeGate)
        {
            if (_initError is not null || _writeConn is null)
            {
                return onFail(_initError ?? "database not open");
            }

            try
            {
                return action(_writeConn);
            }
            catch (Exception ex)
            {
                return onFail(ex.Message);
            }
        }
    }

    internal static long AllocateSeq(SqliteConnection conn, SqliteTransaction tx)
    {
        long next;
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT value FROM schema_meta WHERE key = 'next_history_seq';";
            var scalar = sel.ExecuteScalar();
            next = scalar is null ? 1 : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        }

        using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "INSERT INTO schema_meta (key, value) VALUES ('next_history_seq', $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            upd.Parameters.AddWithValue("$v", next + 1);
            upd.ExecuteNonQuery();
        }

        return next;
    }

    public void Dispose()
    {
        lock (_writeGate)
        {
            _writeConn?.Dispose();
            _writeConn = null;
        }
    }
}

/// <summary>已写入数据库的一个文件行。</summary>
internal readonly record struct SavedFileRow(long Seq, TransferFile File);

public sealed class SqliteTrustStore(SqliteDatabase db) : ITrustStore
{
    private readonly Subject<Unit> _changes = new();

    public IObservable<Unit> Changes => _changes;

    public IReadOnlyList<TrustedDevice> All() =>
        db.WithRead<IReadOnlyList<TrustedDevice>>(
            conn =>
            {
                var list = new List<TrustedDevice>();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT device_id, display_name, device_type, public_key, auto_accept, paired_at, last_ip, last_port FROM trusted_device ORDER BY paired_at ASC;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    list.Add(ReadTrusted(r));
                }

                return list;
            },
            _ => []);

    public TrustedDevice? Get(DeviceId id) =>
        db.WithRead<TrustedDevice?>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT device_id, display_name, device_type, public_key, auto_accept, paired_at, last_ip, last_port FROM trusted_device WHERE device_id = $id;";
                cmd.Parameters.AddWithValue("$id", id.Value.ToArray());
                using var r = cmd.ExecuteReader();
                return r.Read() ? ReadTrusted(r) : null;
            },
            _ => null);

    public StoreResult Upsert(TrustedDevice d)
    {
        var r = db.WithWrite<StoreResult>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO trusted_device (device_id, display_name, device_type, public_key, auto_accept, paired_at, last_ip, last_port)
                    VALUES ($id, $name, $type, $pk, $auto, $paired, $ip, $port)
                    ON CONFLICT(device_id) DO UPDATE SET
                      display_name = excluded.display_name,
                      device_type = excluded.device_type,
                      public_key = excluded.public_key,
                      auto_accept = excluded.auto_accept,
                      paired_at = excluded.paired_at,
                      last_ip = excluded.last_ip,
                      last_port = excluded.last_port;
                    """;
                cmd.Parameters.AddWithValue("$id", d.DeviceId.Value.ToArray());
                cmd.Parameters.AddWithValue("$name", d.DisplayName);
                cmd.Parameters.AddWithValue("$type", (int)d.DeviceType);
                cmd.Parameters.AddWithValue("$pk", d.PublicKey.ToArray());
                cmd.Parameters.AddWithValue("$auto", d.AutoAccept ? 1 : 0);
                cmd.Parameters.AddWithValue("$paired", d.PairedAtUtcMs);
                cmd.Parameters.AddWithValue("$ip", d.LastAddress is { } ip ? (object)(long)ip.Bits : DBNull.Value);
                cmd.Parameters.AddWithValue("$port", d.LastPort is { } p ? (object)p : DBNull.Value);
                cmd.ExecuteNonQuery();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));
        if (r is StoreResult.Ok)
        {
            _changes.OnNext(Unit.Value);
        }

        return r;
    }

    public StoreResult Delete(DeviceId id)
    {
        var r = db.WithWrite<StoreResult>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM trusted_device WHERE device_id = $id;";
                cmd.Parameters.AddWithValue("$id", id.Value.ToArray());
                cmd.ExecuteNonQuery();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));
        if (r is StoreResult.Ok)
        {
            _changes.OnNext(Unit.Value);
        }

        return r;
    }

    public StoreResult SetAutoAccept(DeviceId id, bool on)
    {
        var r = db.WithWrite<StoreResult>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE trusted_device SET auto_accept = $on WHERE device_id = $id;";
                cmd.Parameters.AddWithValue("$on", on ? 1 : 0);
                cmd.Parameters.AddWithValue("$id", id.Value.ToArray());
                cmd.ExecuteNonQuery();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));
        if (r is StoreResult.Ok)
        {
            _changes.OnNext(Unit.Value);
        }

        return r;
    }

    public StoreResult UpdateName(DeviceId id, string name)
    {
        var r = db.WithWrite<StoreResult>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE trusted_device SET display_name = $name WHERE device_id = $id;";
                cmd.Parameters.AddWithValue("$name", name);
                cmd.Parameters.AddWithValue("$id", id.Value.ToArray());
                cmd.ExecuteNonQuery();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));
        if (r is StoreResult.Ok)
        {
            _changes.OnNext(Unit.Value);
        }

        return r;
    }

    public StoreResult RecordAddress(DeviceId id, Ipv4 ip, int port) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE trusted_device SET last_ip = $ip, last_port = $port WHERE device_id = $id;";
                cmd.Parameters.AddWithValue("$ip", (long)ip.Bits);
                cmd.Parameters.AddWithValue("$port", port);
                cmd.Parameters.AddWithValue("$id", id.Value.ToArray());
                cmd.ExecuteNonQuery();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    private static TrustedDevice ReadTrusted(SqliteDataReader r)
    {
        var id = new DeviceId(Bytes16.Of((byte[])r["device_id"]));
        var name = (string)r["display_name"];
        var typeCode = Convert.ToByte(r["device_type"], CultureInfo.InvariantCulture);
        var type = Enum.IsDefined((DeviceType)typeCode) ? (DeviceType)typeCode : DeviceType.Android;
        var pk = Bytes.Of((byte[])r["public_key"]);
        var auto = Convert.ToInt64(r["auto_accept"], CultureInfo.InvariantCulture) != 0;
        var pairedAt = Convert.ToInt64(r["paired_at"], CultureInfo.InvariantCulture);
        Ipv4? lastIp = r["last_ip"] is DBNull ? null : new Ipv4((uint)Convert.ToInt64(r["last_ip"], CultureInfo.InvariantCulture));
        int? lastPort = r["last_port"] is DBNull ? null : Convert.ToInt32(r["last_port"], CultureInfo.InvariantCulture);
        return new TrustedDevice(id, name, type, pk, auto, pairedAt, lastIp, lastPort);
    }
}

public sealed class SqliteHistoryStore(SqliteDatabase db) : IHistoryStore
{
    public TextRecord? FindText(DeviceId peer, MessageId id) =>
        db.WithRead<TextRecord?>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT seq, peer_id, message_id, direction, peer_name, text_utf8, sent_at, recorded_at, recorded_tz, status FROM text_message WHERE peer_id = $peer AND message_id = $mid;";
                cmd.Parameters.AddWithValue("$peer", peer.Value.ToArray());
                cmd.Parameters.AddWithValue("$mid", id.Value.ToArray());
                using var r = cmd.ExecuteReader();
                return r.Read() ? ReadText(r) : null;
            },
            _ => null);

    public StoreResult AppendText(TextRecord r) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                using var tx = conn.BeginTransaction();
                var seq = SqliteDatabase.AllocateSeq(conn, tx);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO text_message (seq, peer_id, message_id, direction, peer_name, text_utf8, sent_at, recorded_at, recorded_tz, status)
                    VALUES ($seq, $peer, $mid, $dir, $pname, $utf8, $sent, $rec, $tz, $status);
                    """;
                cmd.Parameters.AddWithValue("$seq", seq);
                cmd.Parameters.AddWithValue("$peer", r.Peer.Value.ToArray());
                cmd.Parameters.AddWithValue("$mid", r.MessageId.Value.ToArray());
                cmd.Parameters.AddWithValue("$dir", (int)r.Direction);
                cmd.Parameters.AddWithValue("$pname", r.PeerName);
                cmd.Parameters.AddWithValue("$utf8", r.TextUtf8.ToArray());
                cmd.Parameters.AddWithValue("$sent", r.SentAtUtcMs);
                cmd.Parameters.AddWithValue("$rec", r.RecordedAt.UtcMs);
                cmd.Parameters.AddWithValue("$tz", r.RecordedAt.OffsetMin);
                cmd.Parameters.AddWithValue("$status", (int)r.Status);
                try
                {
                    cmd.ExecuteNonQuery();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    tx.Rollback();
                    return new StoreResult.Duplicate();
                }

                tx.Commit();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    public StoreResult UpdateTextStatus(MessageId id, DeviceId peer, TextStatus s) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE text_message SET status = $s WHERE peer_id = $peer AND message_id = $mid;";
                cmd.Parameters.AddWithValue("$s", (int)s);
                cmd.Parameters.AddWithValue("$peer", peer.Value.ToArray());
                cmd.Parameters.AddWithValue("$mid", id.Value.ToArray());
                cmd.ExecuteNonQuery();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    public StoreResult UpsertFile(FileRecord r) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                using var tx = conn.BeginTransaction();
                using (var tcmd = conn.CreateCommand())
                {
                    tcmd.Transaction = tx;
                    tcmd.CommandText = """
                        INSERT INTO transfer_task (transfer_id, peer_id, peer_name, direction, state, interrupt_reason, interrupt_detail, receive_dir, recorded_at, recorded_tz, updated_at)
                        VALUES ($tid, $peer, $pname, $dir, $state, $ir, $id, NULL, $rec, $tz, $upd)
                        ON CONFLICT(transfer_id) DO UPDATE SET
                          state = excluded.state,
                          interrupt_reason = excluded.interrupt_reason,
                          interrupt_detail = excluded.interrupt_detail,
                          updated_at = excluded.updated_at;
                        """;
                    tcmd.Parameters.AddWithValue("$tid", r.File.TransferId.Value.ToArray());
                    tcmd.Parameters.AddWithValue("$peer", r.Peer.Value.ToArray());
                    tcmd.Parameters.AddWithValue("$pname", r.PeerName);
                    tcmd.Parameters.AddWithValue("$dir", (int)r.Direction);
                    tcmd.Parameters.AddWithValue("$state", (int)r.TaskState);
                    tcmd.Parameters.AddWithValue("$ir", r.Interrupt is { } i ? (object)(int)i.Reason : DBNull.Value);
                    tcmd.Parameters.AddWithValue("$id", r.Interrupt?.Detail is { } d ? (object)d : DBNull.Value);
                    tcmd.Parameters.AddWithValue("$rec", r.RecordedAt.UtcMs);
                    tcmd.Parameters.AddWithValue("$tz", r.RecordedAt.OffsetMin);
                    tcmd.Parameters.AddWithValue("$upd", db.Clock.WallMs());
                    tcmd.ExecuteNonQuery();
                }

                db.SavedFiles.Remove(r.File.TransferId);
                SqliteTaskStore.UpsertFileRow(conn, tx, r.File);
                tx.Commit();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    /// <summary>最新的 <paramref name="limit"/> 条记录（按 recorded_at、seq），以从早到晚的顺序返回（20.2）。</summary>
    public ListResult<HistoryRecord> List(int limit = 10_000, int textPrefixBytes = int.MaxValue) =>
        db.WithRead<ListResult<HistoryRecord>>(
            conn =>
            {
                var items = new List<HistoryRecord>();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT
                      0 AS kind,
                      t.seq AS seq, t.recorded_at AS rec_at, t.recorded_tz AS rec_tz,
                      t.peer_id AS peer_id, t.peer_name AS peer_name, t.direction AS direction,
                      t.message_id AS msg_id, substr(t.text_utf8, 1, $pre) AS text_utf8, length(t.text_utf8) AS text_len, t.sent_at AS sent_at, t.status AS text_status,
                      NULL AS transfer_id, NULL AS file_index, NULL AS original_name, NULL AS size, NULL AS mime, NULL AS mtime,
                      NULL AS file_state, NULL AS persisted, NULL AS sha256, NULL AS source_ref, NULL AS temp_ref,
                      NULL AS started_at, NULL AS last_write_at, NULL AS final_name, NULL AS full_path, NULL AS stored_ref,
                      NULL AS task_state, NULL AS interrupt_reason, NULL AS interrupt_detail
                    FROM text_message t
                    UNION ALL
                    SELECT
                      1 AS kind,
                      f.seq AS seq, k.recorded_at AS rec_at, k.recorded_tz AS rec_tz,
                      k.peer_id AS peer_id, k.peer_name AS peer_name, k.direction AS direction,
                      NULL AS msg_id, NULL AS text_utf8, NULL AS text_len, NULL AS sent_at, NULL AS text_status,
                      f.transfer_id AS transfer_id, f.file_index AS file_index, f.original_name AS original_name, f.size AS size, f.mime AS mime, f.mtime AS mtime,
                      f.state AS file_state, f.persisted AS persisted, f.sha256 AS sha256, f.source_ref AS source_ref, f.temp_ref AS temp_ref,
                      f.started_at AS started_at, f.last_write_at AS last_write_at, f.final_name AS final_name, f.full_path AS full_path, f.stored_ref AS stored_ref,
                      k.state AS task_state, k.interrupt_reason AS interrupt_reason, k.interrupt_detail AS interrupt_detail
                    FROM transfer_file f
                    INNER JOIN transfer_task k ON f.transfer_id = k.transfer_id
                    ORDER BY rec_at DESC, seq DESC
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$lim", limit);

                // RV-M4：传输记录页只读正文前缀，完整正文在复制或搜索时再按 seq 读取
                cmd.Parameters.AddWithValue("$pre", Math.Max(textPrefixBytes, 0));
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var kind = r.GetInt32(0);
                    var seq = r.GetInt64(1);
                    var recAt = new RecordTime(r.GetInt64(2), r.GetInt32(3));
                    var peer = new DeviceId(Bytes16.Of((byte[])r["peer_id"]));
                    var peerName = (string)r["peer_name"];
                    var dir = (Direction)Convert.ToInt32(r["direction"], CultureInfo.InvariantCulture);
                    if (kind == 0)
                    {
                        var mid = new MessageId(Bytes16.Of((byte[])r["msg_id"]));
                        var utf8 = Bytes.Of((byte[])r["text_utf8"]);
                        var sentAt = Convert.ToInt64(r["sent_at"], CultureInfo.InvariantCulture);
                        var st = (TextStatus)Convert.ToInt32(r["text_status"], CultureInfo.InvariantCulture);
                        var fullLength = Convert.ToInt64(r["text_len"], CultureInfo.InvariantCulture);
                        items.Add(new HistoryRecord.Text(new TextRecord(seq, peer, peerName, mid, dir, utf8, sentAt, recAt, st), fullLength > utf8.Length ? fullLength : null));
                    }
                    else
                    {
                        var file = SqliteTaskStore.ReadFile(r, "transfer_id", "file_index", "seq", "original_name", "size", "mime", "mtime", "file_state", "persisted", "sha256", "source_ref", "temp_ref", "started_at", "last_write_at", "final_name", "full_path", "stored_ref");
                        var taskState = (TaskState)Convert.ToInt32(r["task_state"], CultureInfo.InvariantCulture);
                        InterruptInfo? interrupt = r["interrupt_reason"] is DBNull
                            ? null
                            : new InterruptInfo((InterruptReason)Convert.ToInt32(r["interrupt_reason"], CultureInfo.InvariantCulture), r["interrupt_detail"] as string);
                        items.Add(new HistoryRecord.File(new FileRecord(file, peer, peerName, dir, recAt, taskState, interrupt)));
                    }
                }

                // 先按从新到旧取出最新的 limit 条，再翻转为从早到晚
                items.Reverse();
                return new ListResult<HistoryRecord>.Ok(new ValueList<HistoryRecord>(items));
            },
            err => new ListResult<HistoryRecord>.Failed(err));

    public ListResult<TextHeader> ListTextHeaders(int limit = 10_000) =>
        db.WithRead<ListResult<TextHeader>>(
            conn =>
            {
                // 只读摘要与正文长度，不读正文（RV-M3）
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT seq, peer_id, direction, status, length(text_utf8) AS byte_length
                    FROM text_message
                    ORDER BY recorded_at DESC, seq DESC
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$lim", Math.Max(limit, 0));
                var items = new List<TextHeader>();
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    items.Add(new TextHeader(
                        r.GetInt64(0),
                        new DeviceId(Bytes16.Of((byte[])r["peer_id"])),
                        (Direction)r.GetInt32(2),
                        (TextStatus)r.GetInt32(3),
                        r.GetInt64(4)));
                }

                items.Reverse();
                return new ListResult<TextHeader>.Ok(new ValueList<TextHeader>(items));
            },
            err => new ListResult<TextHeader>.Failed(err));

    public ListResult<TextRecord> LoadTexts(IReadOnlyList<long> seqs) =>
        db.WithRead<ListResult<TextRecord>>(
            conn =>
            {
                var items = new List<TextRecord>();
                foreach (var chunk in seqs.Chunk(LoadTextsChunk))
                {
                    using var cmd = conn.CreateCommand();
                    var names = new List<string>(chunk.Length);
                    for (var i = 0; i < chunk.Length; i++)
                    {
                        names.Add("$s" + i.ToString(CultureInfo.InvariantCulture));
                        cmd.Parameters.AddWithValue(names[i], chunk[i]);
                    }

                    cmd.CommandText = $"SELECT seq, peer_id, message_id, direction, peer_name, text_utf8, sent_at, recorded_at, recorded_tz, status FROM text_message WHERE seq IN ({string.Join(", ", names)});";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        items.Add(ReadText(r));
                    }
                }

                return new ListResult<TextRecord>.Ok(new ValueList<TextRecord>(items));
            },
            err => new ListResult<TextRecord>.Failed(err));

    /// <summary>LoadTexts 每条语句的参数个数（低于 SQLite 默认的 999 个上限）。</summary>
    private const int LoadTextsChunk = 500;

    public StoreResult Delete(RecordId id) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM text_message WHERE seq = $seq;";
                cmd.Parameters.AddWithValue("$seq", id.Seq);
                cmd.ExecuteNonQuery();
                SqliteDatabase.TruncateWal(conn);
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    public StoreResult DeleteFileRecord(TransferId id, int index) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                db.SavedFiles.Remove(id);
                using var tx = conn.BeginTransaction();
                var tid = id.Value.ToArray();
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM transfer_file WHERE transfer_id = $tid AND file_index = $idx;";
                    del.Parameters.AddWithValue("$tid", tid);
                    del.Parameters.AddWithValue("$idx", index);
                    del.ExecuteNonQuery();
                }

                long remaining;
                using (var cnt = conn.CreateCommand())
                {
                    cnt.Transaction = tx;
                    cnt.CommandText = "SELECT COUNT(*) FROM transfer_file WHERE transfer_id = $tid;";
                    cnt.Parameters.AddWithValue("$tid", tid);
                    remaining = Convert.ToInt64(cnt.ExecuteScalar(), CultureInfo.InvariantCulture);
                }

                if (remaining == 0)
                {
                    using var dt = conn.CreateCommand();
                    dt.Transaction = tx;
                    dt.CommandText = "DELETE FROM transfer_task WHERE transfer_id = $tid;";
                    dt.Parameters.AddWithValue("$tid", tid);
                    dt.ExecuteNonQuery();
                }

                tx.Commit();
                SqliteDatabase.TruncateWal(conn);
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    public StoreResult ClearAll() =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                db.SavedFiles.Clear();
                using var tx = conn.BeginTransaction();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM text_message; DELETE FROM transfer_file; DELETE FROM transfer_task;";
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
                SqliteDatabase.TruncateWal(conn);
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    /// <summary>
    /// 删除与 <paramref name="peer"/> 的全部文字、任务、文件行和待发送的取消通知（设备列表“删除会话”，D8）；
    /// 不动 trusted_device（由 PairingService.unpair 删除），已接收到磁盘上的文件也保留。
    /// </summary>
    public StoreResult DeletePeerRecords(DeviceId peer) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                // 文件行被删除：SqliteTaskStore.Save 的已写入缓存失效（缓存不按对端索引，全部清空，之后的保存重写全部文件行）
                db.SavedFiles.Clear();
                using var tx = conn.BeginTransaction();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        DELETE FROM text_message WHERE peer_id = $peer;
                        DELETE FROM transfer_file WHERE transfer_id IN (SELECT transfer_id FROM transfer_task WHERE peer_id = $peer);
                        DELETE FROM transfer_task WHERE peer_id = $peer;
                        DELETE FROM pending_cancel WHERE peer_id = $peer;
                        """;
                    cmd.Parameters.AddWithValue("$peer", peer.Value.ToArray());
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
                SqliteDatabase.TruncateWal(conn);
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    private static TextRecord ReadText(SqliteDataReader r) =>
        new(
            Convert.ToInt64(r["seq"], CultureInfo.InvariantCulture),
            new DeviceId(Bytes16.Of((byte[])r["peer_id"])),
            (string)r["peer_name"],
            new MessageId(Bytes16.Of((byte[])r["message_id"])),
            (Direction)Convert.ToInt32(r["direction"], CultureInfo.InvariantCulture),
            Bytes.Of((byte[])r["text_utf8"]),
            Convert.ToInt64(r["sent_at"], CultureInfo.InvariantCulture),
            new RecordTime(Convert.ToInt64(r["recorded_at"], CultureInfo.InvariantCulture), Convert.ToInt32(r["recorded_tz"], CultureInfo.InvariantCulture)),
            (TextStatus)Convert.ToInt32(r["status"], CultureInfo.InvariantCulture));
}

public sealed class SqliteTaskStore(SqliteDatabase db) : ITaskStore
{
    /// <summary>
    /// 写入任务行，并只写入自上次成功保存以来变化了的文件行（M2：多文件任务的每次文件状态变化都立即保存，
    /// 每次都重写全部文件行时，1000 个文件的任务一共要写入数百万行）。写入失败时丢弃该任务的缓存，下次全部重写。
    /// </summary>
    public StoreResult Save(TransferTask t) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                try
                {
                    return SaveLocked(conn, t);
                }
                catch
                {
                    db.SavedFiles.Remove(t.TransferId);
                    throw;
                }
            },
            err => new StoreResult.Failed(err));

    private StoreResult SaveLocked(SqliteConnection conn, TransferTask t)
    {
        db.SavedFiles.TryGetValue(t.TransferId, out var saved);
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO transfer_task (transfer_id, peer_id, peer_name, direction, state, interrupt_reason, interrupt_detail, receive_dir, recorded_at, recorded_tz, updated_at)
                VALUES ($tid, $peer, $pname, $dir, $state, $ir, $id, $rdir, $rec, $tz, $upd)
                ON CONFLICT(transfer_id) DO UPDATE SET
                  peer_name = excluded.peer_name,
                  state = excluded.state,
                  interrupt_reason = excluded.interrupt_reason,
                  interrupt_detail = excluded.interrupt_detail,
                  receive_dir = excluded.receive_dir,
                  updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$tid", t.TransferId.Value.ToArray());
            cmd.Parameters.AddWithValue("$peer", t.Peer.Value.ToArray());
            cmd.Parameters.AddWithValue("$pname", t.PeerName);
            cmd.Parameters.AddWithValue("$dir", (int)t.Direction);
            cmd.Parameters.AddWithValue("$state", (int)t.State);
            cmd.Parameters.AddWithValue("$ir", t.Interrupt is { } i ? (object)(int)i.Reason : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", t.Interrupt?.Detail is { } d ? (object)d : DBNull.Value);
            cmd.Parameters.AddWithValue("$rdir", t.ReceiveDir is { } rd ? (object)rd.Serialize() : DBNull.Value);
            cmd.Parameters.AddWithValue("$rec", t.RecordedAt.UtcMs);
            cmd.Parameters.AddWithValue("$tz", t.RecordedAt.OffsetMin);
            cmd.Parameters.AddWithValue("$upd", t.UpdatedAtUtcMs);
            cmd.ExecuteNonQuery();
        }

        var written = new List<SavedFileRow>();
        using (var rows = new FileRowWriter(conn, tx))
        {
            foreach (var f in t.Files)
            {
                SavedFileRow? prev = saved is not null && saved.TryGetValue(f.Index, out var p) ? p : null;
                if (prev is { } same && same.File == f)
                {
                    continue;
                }

                written.Add(new SavedFileRow(rows.Upsert(f, prev?.Seq), f));
            }

            rows.Finish();
        }

        tx.Commit();
        if (t.State.IsTerminal())
        {
            // 已结束的任务不再频繁保存，不必保留缓存
            db.SavedFiles.Remove(t.TransferId);
        }
        else
        {
            if (saved is null)
            {
                saved = [];
                db.SavedFiles[t.TransferId] = saved;
            }

            foreach (var row in written)
            {
                saved[row.File.Index] = row;
            }
        }

        return new StoreResult.Ok();
    }

    public TransferTask? Get(TransferId id) =>
        db.WithRead<TransferTask?>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT transfer_id, peer_id, peer_name, direction, state, interrupt_reason, interrupt_detail, receive_dir, recorded_at, recorded_tz, updated_at FROM transfer_task WHERE transfer_id = $tid;";
                cmd.Parameters.AddWithValue("$tid", id.Value.ToArray());
                using var r = cmd.ExecuteReader();
                if (!r.Read())
                {
                    return null;
                }

                var task = ReadTaskHeader(r);
                r.Close();
                return task with { Files = ReadFiles(conn, id) };
            },
            _ => null);

    public IReadOnlyList<TransferTask> Unfinished() =>
        db.WithRead<IReadOnlyList<TransferTask>>(
            conn =>
            {
                var headers = new List<TransferTask>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT transfer_id, peer_id, peer_name, direction, state, interrupt_reason, interrupt_detail, receive_dir, recorded_at, recorded_tz, updated_at FROM transfer_task WHERE state < 10 ORDER BY recorded_at ASC;";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        headers.Add(ReadTaskHeader(r));
                    }
                }

                return [.. headers.Select(t => t with { Files = ReadFiles(conn, t.TransferId) })];
            },
            _ => []);

    /// <summary>与 <paramref name="peer"/> 的最近 <paramref name="limit"/> 个任务（含已结束的），按记录时间升序；会话界面据此显示上次运行留下的文件任务。</summary>
    public IReadOnlyList<TransferTask> RecentForPeer(DeviceId peer, int limit) =>
        db.WithRead<IReadOnlyList<TransferTask>>(
            conn =>
            {
                var headers = new List<TransferTask>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT transfer_id, peer_id, peer_name, direction, state, interrupt_reason, interrupt_detail, receive_dir, recorded_at, recorded_tz, updated_at FROM transfer_task WHERE peer_id = $peer ORDER BY recorded_at DESC LIMIT $lim;";
                    cmd.Parameters.AddWithValue("$peer", peer.Value.ToArray());
                    cmd.Parameters.AddWithValue("$lim", limit);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        headers.Add(ReadTaskHeader(r));
                    }
                }

                headers.Reverse();
                return [.. headers.Select(t => t with { Files = ReadFiles(conn, t.TransferId) })];
            },
            _ => []);

    public StoreResult AddPendingCancel(DeviceId peer, TransferId id) =>
        db.WithWrite<StoreResult>(
            conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT OR IGNORE INTO pending_cancel (peer_id, transfer_id, created_at) VALUES ($peer, $tid, $at);";
                cmd.Parameters.AddWithValue("$peer", peer.Value.ToArray());
                cmd.Parameters.AddWithValue("$tid", id.Value.ToArray());
                cmd.Parameters.AddWithValue("$at", db.Clock.WallMs());
                cmd.ExecuteNonQuery();
                return new StoreResult.Ok();
            },
            err => new StoreResult.Failed(err));

    public IReadOnlyList<TransferId> TakePendingCancels(DeviceId peer) =>
        db.WithWrite<IReadOnlyList<TransferId>>(
            conn =>
            {
                using var tx = conn.BeginTransaction();
                var list = new List<TransferId>();
                var peerBytes = peer.Value.ToArray();
                using (var sel = conn.CreateCommand())
                {
                    sel.Transaction = tx;
                    sel.CommandText = "SELECT transfer_id FROM pending_cancel WHERE peer_id = $peer ORDER BY created_at ASC;";
                    sel.Parameters.AddWithValue("$peer", peerBytes);
                    using var r = sel.ExecuteReader();
                    while (r.Read())
                    {
                        list.Add(new TransferId(Bytes16.Of((byte[])r["transfer_id"])));
                    }
                }

                if (list.Count > 0)
                {
                    using var del = conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM pending_cancel WHERE peer_id = $peer;";
                    del.Parameters.AddWithValue("$peer", peerBytes);
                    del.ExecuteNonQuery();
                }

                tx.Commit();
                return list;
            },
            _ => []);

    internal static void UpsertFileRow(SqliteConnection conn, SqliteTransaction tx, TransferFile f)
    {
        using var rows = new FileRowWriter(conn, tx);
        rows.Upsert(f, knownSeq: null);
        rows.Finish();
    }

    /// <summary>
    /// 在一个事务内写入多个 transfer_file 行：查询与插入语句各创建一次、逐行重新绑定参数；新行的 seq 只读出一次、
    /// 依次分配，<see cref="Finish"/> 时写回 next_history_seq（结果与逐行调用 AllocateSeq 相同）。
    /// </summary>
    private sealed class FileRowWriter : IDisposable
    {
        private static readonly string[] UpsertParams =
            ["$tid", "$idx", "$seq", "$name", "$size", "$mime", "$mtime", "$state", "$persisted", "$sha", "$src", "$tmp", "$started", "$lwa", "$fname", "$fpath", "$sref"];

        private readonly SqliteConnection _conn;
        private readonly SqliteTransaction _tx;
        private readonly SqliteCommand _select;
        private readonly SqliteCommand _upsert;
        private readonly SqliteParameter _selTid;
        private readonly SqliteParameter _selIdx;
        private readonly Dictionary<string, SqliteParameter> _p = [];
        private long? _nextSeq;
        private bool _allocated;

        public FileRowWriter(SqliteConnection conn, SqliteTransaction tx)
        {
            _conn = conn;
            _tx = tx;
            _select = conn.CreateCommand();
            _select.Transaction = tx;
            _select.CommandText = "SELECT seq FROM transfer_file WHERE transfer_id = $tid AND file_index = $idx;";
            _selTid = _select.Parameters.AddWithValue("$tid", DBNull.Value);
            _selIdx = _select.Parameters.AddWithValue("$idx", DBNull.Value);

            _upsert = conn.CreateCommand();
            _upsert.Transaction = tx;
            _upsert.CommandText = """
                INSERT INTO transfer_file (
                  transfer_id, file_index, seq, original_name, size, mime, mtime,
                  state, persisted, sha256, source_ref, temp_ref, started_at, last_write_at,
                  final_name, full_path, stored_ref)
                VALUES (
                  $tid, $idx, $seq, $name, $size, $mime, $mtime,
                  $state, $persisted, $sha, $src, $tmp, $started, $lwa,
                  $fname, $fpath, $sref)
                ON CONFLICT(transfer_id, file_index) DO UPDATE SET
                  size = excluded.size,
                  mtime = excluded.mtime,
                  state = excluded.state,
                  persisted = excluded.persisted,
                  sha256 = excluded.sha256,
                  source_ref = excluded.source_ref,
                  temp_ref = excluded.temp_ref,
                  started_at = excluded.started_at,
                  last_write_at = excluded.last_write_at,
                  final_name = excluded.final_name,
                  full_path = excluded.full_path,
                  stored_ref = excluded.stored_ref;
                """;
            foreach (var name in UpsertParams)
            {
                _p[name] = _upsert.Parameters.AddWithValue(name, DBNull.Value);
            }
        }

        /// <summary>插入或更新一行并返回它的 seq。<paramref name="knownSeq"/> 是已知已存在的行的 seq（省去查询）；已存在的行保留原来的 seq。</summary>
        public long Upsert(TransferFile f, long? knownSeq)
        {
            var tid = f.TransferId.Value.ToArray();
            var seq = knownSeq ?? ExistingSeq(tid, f.Index) ?? NextSeq();
            _p["$tid"].Value = tid;
            _p["$idx"].Value = f.Index;
            _p["$seq"].Value = seq;
            _p["$name"].Value = f.OriginalName;
            _p["$size"].Value = f.Size;
            _p["$mime"].Value = f.Mime;
            _p["$mtime"].Value = f.Mtime is { } m ? m : DBNull.Value;
            _p["$state"].Value = (int)f.State;
            _p["$persisted"].Value = f.Persisted;
            _p["$sha"].Value = f.Sha256 is { } s ? s.ToArray() : DBNull.Value;
            _p["$src"].Value = f.SourceRef is { } sr ? sr.Value : DBNull.Value;
            _p["$tmp"].Value = f.TempRef is { } tr ? tr.Value : DBNull.Value;
            _p["$started"].Value = f.StartedAt is { } dt ? dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) : DBNull.Value;
            _p["$lwa"].Value = f.LastWriteAtUtcMs is { } lwa ? lwa : DBNull.Value;
            _p["$fname"].Value = f.FinalName is { } fn ? fn : DBNull.Value;
            _p["$fpath"].Value = f.FullPath is { } fp ? fp : DBNull.Value;
            _p["$sref"].Value = f.StoredRef is { } st ? st.Value : DBNull.Value;
            _upsert.ExecuteNonQuery();
            return seq;
        }

        /// <summary>写回下一个可用的 seq（没有新行时不写）。</summary>
        public void Finish()
        {
            if (!_allocated)
            {
                return;
            }

            using var upd = _conn.CreateCommand();
            upd.Transaction = _tx;
            upd.CommandText = "INSERT INTO schema_meta (key, value) VALUES ('next_history_seq', $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            upd.Parameters.AddWithValue("$v", _nextSeq!.Value);
            upd.ExecuteNonQuery();
            _allocated = false;
        }

        public void Dispose()
        {
            _select.Dispose();
            _upsert.Dispose();
        }

        private long? ExistingSeq(byte[] tid, int index)
        {
            _selTid.Value = tid;
            _selIdx.Value = index;
            var v = _select.ExecuteScalar();
            return v is not null and not DBNull ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : null;
        }

        private long NextSeq()
        {
            if (_nextSeq is null)
            {
                using var sel = _conn.CreateCommand();
                sel.Transaction = _tx;
                sel.CommandText = "SELECT value FROM schema_meta WHERE key = 'next_history_seq';";
                var scalar = sel.ExecuteScalar();
                _nextSeq = scalar is null ? 1 : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            }

            var seq = _nextSeq.Value;
            _nextSeq = seq + 1;
            _allocated = true;
            return seq;
        }
    }

    private static ValueList<TransferFile> ReadFiles(SqliteConnection conn, TransferId id)
    {
        var list = new List<TransferFile>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT transfer_id, file_index, seq, original_name, size, mime, mtime, state, persisted, sha256, source_ref, temp_ref, started_at, last_write_at, final_name, full_path, stored_ref FROM transfer_file WHERE transfer_id = $tid ORDER BY file_index ASC;";
        cmd.Parameters.AddWithValue("$tid", id.Value.ToArray());
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(ReadFile(r, "transfer_id", "file_index", "seq", "original_name", "size", "mime", "mtime", "state", "persisted", "sha256", "source_ref", "temp_ref", "started_at", "last_write_at", "final_name", "full_path", "stored_ref"));
        }

        return new ValueList<TransferFile>(list);
    }

    private static TransferTask ReadTaskHeader(SqliteDataReader r)
    {
        var tid = new TransferId(Bytes16.Of((byte[])r["transfer_id"]));
        var peer = new DeviceId(Bytes16.Of((byte[])r["peer_id"]));
        var peerName = (string)r["peer_name"];
        var dir = (Direction)Convert.ToInt32(r["direction"], CultureInfo.InvariantCulture);
        var state = (TaskState)Convert.ToInt32(r["state"], CultureInfo.InvariantCulture);
        InterruptInfo? interrupt = r["interrupt_reason"] is DBNull
            ? null
            : new InterruptInfo((InterruptReason)Convert.ToInt32(r["interrupt_reason"], CultureInfo.InvariantCulture), r["interrupt_detail"] as string);
        DirRef? receiveDir = r["receive_dir"] is string rd ? DirRef.Parse(rd) : null;
        var recordedAt = new RecordTime(Convert.ToInt64(r["recorded_at"], CultureInfo.InvariantCulture), Convert.ToInt32(r["recorded_tz"], CultureInfo.InvariantCulture));
        var updatedAt = Convert.ToInt64(r["updated_at"], CultureInfo.InvariantCulture);
        return new TransferTask(tid, peer, peerName, dir, state, interrupt, receiveDir, recordedAt, updatedAt, ValueList<TransferFile>.Empty);
    }

    internal static TransferFile ReadFile(
        SqliteDataReader r,
        string cTid,
        string cIdx,
        string cSeq,
        string cName,
        string cSize,
        string cMime,
        string cMtime,
        string cState,
        string cPersisted,
        string cSha,
        string cSrc,
        string cTmp,
        string cStarted,
        string cLwa,
        string cFname,
        string cFpath,
        string cSref)
    {
        var tid = new TransferId(Bytes16.Of((byte[])r[cTid]));
        var idx = Convert.ToInt32(r[cIdx], CultureInfo.InvariantCulture);
        var seq = Convert.ToInt64(r[cSeq], CultureInfo.InvariantCulture);
        var name = (string)r[cName];
        var size = Convert.ToInt64(r[cSize], CultureInfo.InvariantCulture);
        var mime = (string)r[cMime];
        long? mtime = r[cMtime] is DBNull ? null : Convert.ToInt64(r[cMtime], CultureInfo.InvariantCulture);
        var state = (FileState)Convert.ToInt32(r[cState], CultureInfo.InvariantCulture);
        var persisted = Convert.ToInt64(r[cPersisted], CultureInfo.InvariantCulture);
        Bytes? sha = r[cSha] is byte[] sb ? Bytes.Of(sb) : null;
        SourceRef? src = r[cSrc] is string sr ? new SourceRef(sr) : null;
        TempRef? tmp = r[cTmp] is string tr ? new TempRef(tr) : null;
        DateTime? startedAt = r[cStarted] is string st && DateTime.TryParseExact(st, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : null;
        long? lwa = r[cLwa] is DBNull ? null : Convert.ToInt64(r[cLwa], CultureInfo.InvariantCulture);
        var fname = r[cFname] as string;
        var fpath = r[cFpath] as string;
        StoredFileRef? sref = r[cSref] is string sf ? new StoredFileRef(sf) : null;
        return new TransferFile(tid, idx, seq, name, size, mime, mtime, state, persisted, sha, src, tmp, startedAt, lwa, fname, fpath, sref);
    }
}
