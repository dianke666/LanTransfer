using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.PeerCli;

// 控制接口（与 JVM peer-cli 相同，见 interop-tests/README.md）：每行一个 JSON 对象。
// 请求 {"id":N,"cmd":"...",...}；回复 {"id":N,"ok":true,...} 或 {"id":N,"ok":false,"error":"..."}。
// 启动成功后先输出 {"event":"ready",...}。每个请求在单独的任务里处理，等待类命令不阻塞其他命令。
// 状态与原因按 Kotlin 侧的大写下划线形式输出（AwaitingUser → AWAITING_USER），两端的回复可以直接比较。

internal sealed class PeerController : IDisposable
{
    private const long DefaultTimeoutMs = 30_000;
    private const int LogLimit = 400;

    private readonly Ipv4 _address;
    private readonly string _name;
    private readonly string _receiveDir;
    private readonly string _textsDir;
    private readonly StreamWriter _log;
    private readonly Lock _logGate = new();
    private readonly StreamWriter _out;
    private readonly Lock _outGate = new();
    private readonly NetControl _control = new();
    private readonly DeviceIdentity _identity;
    private readonly MemoryTrustStore _trust = new();
    private readonly PathSourceFiles _sources = new();
    private readonly EngineHost _host;

    private readonly Lock _noticeGate = new();
    private readonly List<PairingNotice.Finished> _pairingNotices = [];
    private readonly ObservableState<int> _pairingNoticeCount = new(0);
    private int _pairingNoticeCursor;

    private readonly HashSet<TransferId> _seenOffers = [];
    private readonly ObservableState<QrScreenState?> _qrState = new(null);
    private readonly Lock _qrGate = new();
    private CancellationTokenSource? _qrCts;

    private readonly List<IDisposable> _subscriptions = [];

    public PeerController(Ipv4 address, string work, string name)
    {
        _address = address;
        _name = name;
        _receiveDir = Path.Combine(work, "received");
        _textsDir = Path.Combine(work, "texts");
        Directory.CreateDirectory(_receiveDir);
        Directory.CreateDirectory(_textsDir);
        _log = new StreamWriter(new FileStream(Path.Combine(work, "peer.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        _identity = new DeviceIdentity(new DeviceId(Bytes16.Of(SecureRng.Instance.NextBytes(16))), X25519KeyPair.FromPrivateKey(SecureRng.Instance.NextBytes(32)), name);
        var db = new MemoryDatabase();
        var network = new VirtualNetworkMonitor(address);
        var ports = new EnginePorts(
            new MappedTransport(address, _control, network),
            network,
            new MemoryIdentityStore(_identity),
            _trust,
            new MemoryHistoryStore(db),
            new MemoryTaskStore(db),
            new MemorySettingsStore(new Settings(new DirRef.Path(_receiveDir))),
            new DirectoryReceiveStorage(_receiveDir, FsProfile.Windows),
            _sources,
            new DirectoryTextCache(Path.Combine(work, "cache", "outgoing-text")),
            new MemoryClipboard(),
            new LoggingNotifier(Log),
            new ForegroundLifecycle(),
            SystemClock.Instance,
            SecureRng.Instance);
        _host = new EngineHost(ports, DeviceType.Windows, FsProfile.Windows);
    }

    private EngineServices Services => _host.Services.Value ?? throw new CommandError("engine not started");

    public void Dispose()
    {
        foreach (var s in _subscriptions)
        {
            s.Dispose();
        }

        _host.Dispose();
        _log.Dispose();
    }

    public async Task<int> RunAsync()
    {
        var start = await _host.StartNetworkingAsync().ConfigureAwait(false);
        if (start is not StartResult.Running running)
        {
            Emit(new JsonObject { ["event"] = "fatal", ["error"] = $"StartNetworkingAsync: {start}" });
            return 1;
        }

        Observe(Services);
        Log($"started: device={_identity.DeviceId.Value.ToHex()} address={_address} port={running.Port}");
        Emit(new JsonObject
        {
            ["event"] = "ready",
            ["engine"] = "dotnet",
            ["deviceId"] = _identity.DeviceId.Value.ToHex(),
            ["publicKey"] = _identity.KeyPair.PublicKey.ToHex(),
            ["deviceType"] = Names.Of(DeviceType.Windows),
            ["name"] = _name,
            ["address"] = _address.ToString(),
            ["port"] = running.Port,
            ["receiveDir"] = _receiveDir,
        });

        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        while (await stdin.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            _ = Task.Run(() => HandleLineAsync(line));
        }

        Log("stdin closed, shutting down");
        await _host.ShutdownNetworkingAsync(SessionCloseReason.AppExit).ConfigureAwait(false);
        return 0;
    }

    /// <summary>记录会话事件与各服务的提示，便于定位失败。</summary>
    private void Observe(EngineServices g)
    {
        _subscriptions.Add(g.Pairing.Notices.Subscribe(n =>
        {
            Log($"pairing notice: {n}");
            if (n is PairingNotice.Finished f)
            {
                int count;
                lock (_noticeGate)
                {
                    _pairingNotices.Add(f);
                    count = _pairingNotices.Count;
                }

                // 在 _noticeGate 之外推送：等待方的判断条件会在 ObservableState 的锁内再取 _noticeGate
                _pairingNoticeCount.Value = count;
            }
        }));
        _subscriptions.Add(g.Sessions.Events.Subscribe(e => Log(e switch
        {
            SessionEvent.Opened o => $"session opened: {o.Session}",
            SessionEvent.Closed c => $"session closed: {c.Session} reason={c.Reason}",
            _ => e.ToString(),
        })));
        _subscriptions.Add(g.Sessions.InboundFailures.Subscribe(f => Log($"inbound failure: {f}")));
        _subscriptions.Add(g.Text.Notices.Subscribe(n => Log($"text notice: {n}")));
        _subscriptions.Add(g.Files.Notices.Subscribe(n => Log($"transfer notice: {n}")));
        var last = new Dictionary<TransferId, string>();
        _subscriptions.Add(g.Files.Tasks.Subscribe(list =>
        {
            lock (last)
            {
                foreach (var v in list)
                {
                    var s = $"{Names.Of(v.Task.State)}/{(v.Task.Interrupt is { } i ? Names.Of(i.Reason) : "null")}";
                    if (!last.TryGetValue(v.Id, out var prev) || prev != s)
                    {
                        Log($"task {v.Id.Value.ToHex()} -> {s}");
                        last[v.Id] = s;
                    }
                }
            }
        }));
    }

    private async Task HandleLineAsync(string line)
    {
        JsonNode? id = null;
        JsonObject reply;
        try
        {
            if (JsonNode.Parse(line.TrimStart('\uFEFF')) is not JsonObject req)
            {
                throw new CommandError("request must be a JSON object");
            }

            id = req["id"]?.DeepClone();
            var cmd = req["cmd"]?.GetValue<string>() ?? throw new CommandError("missing 'cmd'");
            Log($"<- {Truncate(line)}");
            var result = await ExecuteAsync(cmd, new Args(req)).ConfigureAwait(false);
            reply = new JsonObject { ["id"] = id?.DeepClone(), ["ok"] = true };
            foreach (var (k, v) in result.ToList())
            {
                result.Remove(k);
                reply[k] = v;
            }
        }
        catch (CommandError e)
        {
            reply = new JsonObject { ["id"] = id?.DeepClone(), ["ok"] = false, ["error"] = e.Message };
        }
        catch (JsonException e)
        {
            reply = new JsonObject { ["id"] = id?.DeepClone(), ["ok"] = false, ["error"] = $"bad request: {e.Message}" };
        }
        catch (Exception e)
        {
            Log($"command failed: {e}");
            reply = new JsonObject { ["id"] = id?.DeepClone(), ["ok"] = false, ["error"] = e.ToString() };
        }

        var text = reply.ToJsonString();
        Log($"-> {Truncate(text)}");
        EmitLine(text);
    }

    private async Task<JsonObject> ExecuteAsync(string cmd, Args a)
    {
        var g = Services;
        switch (cmd)
        {
            case "info":
                return new JsonObject { ["deviceId"] = _identity.DeviceId.Value.ToHex(), ["port"] = _host.ListenPort };
            case "qrShow":
                return await QrShowAsync(a).ConfigureAwait(false);
            case "qrHide":
                QrHide();
                return new JsonObject();
            case "qrScan":
                return Outcome(await g.Pairing.PairByQrAsync(a.Str("text")).ConfigureAwait(false));
            case "pair":
            {
                // device：点选配对（地址取自发现到的设备列表）；否则按 address / port 手动连接
                Target target = a.StrOrNull("device") is { } device
                    ? new Target.Device(new DeviceId(Bytes16.OfHex(device)))
                    : new Target.Address(AddressRules.ParseIpv4(a.Str("address")) ?? throw new CommandError("bad address"), (int)a.Long("port"));
                return Outcome(await g.Pairing.PairAsync(target, a.Bool("force", false)).ConfigureAwait(false));
            }

            case "devices":
                return new JsonObject
                {
                    ["status"] = g.Discovery.Status.Value.ToString(),
                    ["devices"] = JsonArrays.Of(g.Discovery.Devices.Value.Select(e => (JsonNode)DeviceJson(e))),
                };
            case "waitDevice":
            {
                var id = new DeviceId(Bytes16.OfHex(a.Str("deviceId")));
                var list = await AwaitAsync("discovered device", a, ct => g.Discovery.Devices.FirstAsync(l => l.Any(e => e.DeviceId == id), ct), () => g.Discovery.Status.Value.ToString()).ConfigureAwait(false);
                return new JsonObject { ["device"] = DeviceJson(list.First(e => e.DeviceId == id)) };
            }

            case "waitPairing":
                return await WaitPairingAsync(a).ConfigureAwait(false);
            case "respondPairing":
                g.Pairing.Respond(new RequestId(a.Long("requestId")), a.Bool("accept", true));
                return new JsonObject();
            case "waitPairingNotice":
                return await WaitPairingNoticeAsync(a).ConfigureAwait(false);
            case "trusted":
                return new JsonObject
                {
                    ["devices"] = JsonArrays.Of(_trust.All().Select(d => (JsonNode)new JsonObject
                    {
                        ["deviceId"] = d.DeviceId.Value.ToHex(),
                        ["name"] = d.DisplayName,
                        ["deviceType"] = Names.Of(d.DeviceType),
                        ["publicKey"] = d.PublicKey.ToHex(),
                        ["autoAccept"] = d.AutoAccept,
                        ["lastAddress"] = d.LastAddress?.ToString(),
                        ["lastPort"] = d.LastPort,
                    })),
                };
            case "unpair":
                return new JsonObject { ["store"] = StoreName(await g.Pairing.UnpairAsync(PeerOf(a)).ConfigureAwait(false)) };
            case "sessions":
                return new JsonObject { ["peers"] = JsonArrays.Of(g.Sessions.Sessions.Value.Keys.Select(k => (JsonNode)k.Value.ToHex())) };
            case "waitSession":
            {
                var peer = PeerOf(a);
                var open = a.Bool("open", true);
                await AwaitAsync($"session open={open}", a, ct => g.Sessions.Sessions.FirstAsync(m => m.ContainsKey(peer) == open, ct)).ConfigureAwait(false);
                return new JsonObject();
            }

            case "sendText":
                return await SendTextAsync(a).ConfigureAwait(false);
            case "waitText":
                return await WaitTextAsync(a).ConfigureAwait(false);
            case "waitReceivedTexts":
                return await WaitReceivedTextsAsync(a).ConfigureAwait(false);
            case "sendFiles":
                return await SendFilesAsync(a).ConfigureAwait(false);
            case "waitOffer":
                return await WaitOfferAsync(a).ConfigureAwait(false);
            case "accept":
                g.Files.Accept(TransferOf(a));
                return new JsonObject();
            case "reject":
                g.Files.Reject(TransferOf(a));
                return new JsonObject();
            case "cancel":
                g.Files.Cancel(TransferOf(a));
                return new JsonObject();
            case "resume":
                return await g.Files.ResumeAsync(TransferOf(a)).ConfigureAwait(false) switch
                {
                    ResumeResult.Started => new JsonObject { ["result"] = "STARTED" },
                    ResumeResult.NotResumable => new JsonObject { ["result"] = "NOT_RESUMABLE" },
                    ResumeResult.ConnectFailed f => new JsonObject { ["result"] = "CONNECT_FAILED", ["failure"] = Names.Of(f.Failure) },
                    var other => new JsonObject { ["result"] = other.ToString() },
                };
            case "task":
                return new JsonObject { ["task"] = TaskJson(FindTask(TransferOf(a)) ?? throw new CommandError("no such task")) };
            case "waitTask":
                return await WaitTaskAsync(a).ConfigureAwait(false);
            case "waitProgress":
                return await WaitProgressAsync(a).ConfigureAwait(false);
            case "throttle":
                _control.BytesPerSec = a.Long("bytesPerSec");
                return new JsonObject();
            case "dropConnections":
                return new JsonObject { ["closed"] = _control.DropAll() };
            case "netStats":
            {
                var stats = new JsonObject { ["bytesRead"] = _control.BytesRead, ["bytesWritten"] = _control.BytesWritten };
                if (a.Bool("reset", false))
                {
                    _control.ResetCounters();
                }

                return stats;
            }

            case "shutdown":
                await _host.ShutdownNetworkingAsync(SessionCloseReason.AppExit).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(200).ConfigureAwait(false);
                    _log.Flush();
                    Environment.Exit(0);
                });
                return new JsonObject();
            default:
                throw new CommandError($"unknown command '{cmd}'");
        }
    }

    // ---- 配对 ----

    private async Task<JsonObject> QrShowAsync(Args a)
    {
        lock (_qrGate)
        {
            if (_qrCts is null)
            {
                var cts = new CancellationTokenSource();
                _qrCts = cts;
                var pairing = Services.Pairing;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var s in pairing.QrScreenAsync(cts.Token).ConfigureAwait(false))
                        {
                            _qrState.Value = s;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                });
            }
        }

        var shown = await AwaitAsync("QR screen", a, ct => _qrState.FirstAsync(s => s is QrScreenState.Showing, ct)).ConfigureAwait(false);
        return new JsonObject { ["text"] = ((QrScreenState.Showing)shown!).Text };
    }

    private void QrHide()
    {
        lock (_qrGate)
        {
            _qrCts?.Cancel();
            _qrCts?.Dispose();
            _qrCts = null;
            _qrState.Value = null;
        }
    }

    private async Task<JsonObject> WaitPairingAsync(Args a)
    {
        var want = a.Str("state");
        Func<PairingUiState, bool> match = want switch
        {
            "REQUEST" => s => s is PairingUiState.Request { Sas: not null },
            "SHOWING_CODE" => s => s is PairingUiState.ShowingCode,
            "IDLE" => s => s is PairingUiState.Idle,
            _ => throw new CommandError($"unknown pairing state '{want}'"),
        };
        var pairing = Services.Pairing;
        var s = await AwaitAsync($"pairing state {want}", a, ct => pairing.State.FirstAsync(match, ct), () => pairing.State.Value.ToString()).ConfigureAwait(false);
        return s switch
        {
            PairingUiState.Request r => new JsonObject { ["state"] = want, ["requestId"] = r.Id.Value, ["sas"] = r.Sas, ["peerId"] = r.Peer.DeviceId.Value.ToHex(), ["peerName"] = r.Peer.DisplayName },
            PairingUiState.ShowingCode c => new JsonObject { ["state"] = want, ["sas"] = c.Sas, ["peerId"] = c.Peer.DeviceId.Value.ToHex(), ["peerName"] = c.Peer.DisplayName },
            _ => new JsonObject { ["state"] = want },
        };
    }

    /// <summary>下一条（给出 role 时为该角色的下一条）尚未取走的配对结束提示；它之前的提示一并视为已取走。</summary>
    private async Task<JsonObject> WaitPairingNoticeAsync(Args a)
    {
        var role = a.StrOrNull("role");
        int from;
        lock (_noticeGate)
        {
            from = _pairingNoticeCursor;
        }

        int? Index()
        {
            lock (_noticeGate)
            {
                for (var i = from; i < _pairingNotices.Count; i++)
                {
                    if (role is null || Names.Of(_pairingNotices[i].Done.Role) == role)
                    {
                        return i;
                    }
                }

                return null;
            }
        }

        await AwaitAsync($"pairing notice {role}", a, ct => _pairingNoticeCount.FirstAsync(_ => Index() is not null, ct)).ConfigureAwait(false);
        PairingNotice.Finished n;
        lock (_noticeGate)
        {
            var i = Index()!.Value;
            _pairingNoticeCursor = Math.Max(_pairingNoticeCursor, i + 1);
            n = _pairingNotices[i];
        }

        return new JsonObject
        {
            ["result"] = Names.Of(n.Done.Result),
            ["role"] = Names.Of(n.Done.Role),
            ["peerId"] = n.Done.Peer.Value.ToHex(),
            ["failure"] = n.Failure is { } f ? Names.Of(f) : null,
        };
    }

    private static JsonObject Outcome(PairingOutcome o) => o switch
    {
        PairingOutcome.Done d => new JsonObject { ["result"] = Names.Of(d.Result), ["failure"] = d.Failure is { } f ? Names.Of(f) : null },
        PairingOutcome.AlreadyTrusted => new JsonObject { ["result"] = "ALREADY_TRUSTED" },
        PairingOutcome.Busy => new JsonObject { ["result"] = "BUSY" },
        PairingOutcome.InvalidQr q => new JsonObject { ["result"] = "INVALID_QR", ["failure"] = Names.UpperSnake(q.Error.ToString()) },
        _ => new JsonObject { ["result"] = o.ToString() },
    };

    private static JsonObject DeviceJson(DeviceEntry e) => new()
    {
        ["deviceId"] = e.DeviceId.Value.ToHex(),
        ["name"] = e.Announcement.DisplayName,
        ["deviceType"] = Names.Of(e.Announcement.DeviceType),
        ["version"] = $"{e.Announcement.Version.Major}.{e.Announcement.Version.Minor}",
        ["address"] = e.Ip.ToString(),
        ["port"] = (int)e.Announcement.Port,
        ["trusted"] = e.Trusted,
    };

    // ---- 文字 ----

    private async Task<JsonObject> SendTextAsync(Args a)
    {
        var bytes = await File.ReadAllBytesAsync(a.Str("file")).ConfigureAwait(false);
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException e)
        {
            throw new CommandError($"text file is not valid UTF-8: {e.Message}");
        }

        return await Services.Text.SendAsync(PeerOf(a), text).ConfigureAwait(false) switch
        {
            SendCheck.Sent s => new JsonObject { ["result"] = "SENT", ["messageId"] = s.Id.Value.ToHex() },
            SendCheck.Empty => new JsonObject { ["result"] = "EMPTY" },
            SendCheck.HasUnpairedSurrogate => new JsonObject { ["result"] = "HAS_UNPAIRED_SURROGATE" },
            SendCheck.TooLong t => new JsonObject { ["result"] = "TOO_LONG", ["bytes"] = t.Utf8Bytes },
            var other => new JsonObject { ["result"] = other.ToString() },
        };
    }

    private async Task<JsonObject> WaitTextAsync(Args a)
    {
        var peer = PeerOf(a);
        var key = new TextKey(peer, new MessageId(Bytes16.OfHex(a.Str("messageId"))));
        var want = Names.Parse<TextStatus>(a.Str("status"));
        var conv = Services.Text.Conversation(peer);
        var list = await AwaitAsync(
            $"text status {Names.Of(want)}",
            a,
            ct => conv.FirstAsync(l => l.Any(t => t.Key == key && (t.Status == want || t.Status == TextStatus.Failed)), ct),
            () => conv.Value.FirstOrDefault(t => t.Key == key)?.Status.ToString() ?? "no item").ConfigureAwait(false);
        var item = list.First(t => t.Key == key);
        if (item.Status != want)
        {
            throw new CommandError($"text {a.Str("messageId")} ended in {Names.Of(item.Status)}");
        }

        return new JsonObject { ["status"] = Names.Of(item.Status) };
    }

    private async Task<JsonObject> WaitReceivedTextsAsync(Args a)
    {
        var peer = PeerOf(a);
        var count = (int)a.Long("count");
        var conv = Services.Text.Conversation(peer);
        var list = await AwaitAsync(
            $"{count} received texts",
            a,
            ct => conv.FirstAsync(l => l.Count(t => t.Direction == Direction.Receive) >= count, ct),
            () => $"{conv.Value.Count(t => t.Direction == Direction.Receive)} received").ConfigureAwait(false);
        var texts = new JsonArray();
        foreach (var t in list.Where(t => t.Direction == Direction.Receive))
        {
            var utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(t.Body);
            var file = Path.Combine(_textsDir, $"{t.Key.MessageId.Value.ToHex()}.txt");
            await File.WriteAllBytesAsync(file, utf8).ConfigureAwait(false);
            texts.Add(new JsonObject
            {
                ["messageId"] = t.Key.MessageId.Value.ToHex(),
                ["status"] = Names.Of(t.Status),
                ["bytes"] = utf8.Length,
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(utf8)),
                ["file"] = file,
            });
        }

        return new JsonObject { ["texts"] = texts };
    }

    // ---- 文件 ----

    private async Task<JsonObject> SendFilesAsync(Args a)
    {
        var files = a.StrList("files");
        // names（可选）：与 files 一一对应，作为 FILE_OFFER 中的文件名
        if (a.Has("names"))
        {
            var names = a.StrList("names");
            if (names.Count != files.Count)
            {
                throw new CommandError("'names' must match 'files'");
            }

            for (var i = 0; i < files.Count; i++)
            {
                _sources.AdvertisedNames[files[i]] = names[i];
            }
        }

        var refs = files.Select(f => new SourceRef(f)).ToList();
        return await Services.Files.SendAsync(PeerOf(a), refs).ConfigureAwait(false) switch
        {
            SendOfferResult.Sent s => new JsonObject { ["result"] = "SENT", ["transferId"] = s.Id.Value.ToHex() },
            SendOfferResult.Empty => new JsonObject { ["result"] = "EMPTY" },
            SendOfferResult.TooMany => new JsonObject { ["result"] = "TOO_MANY" },
            SendOfferResult.Unreadable u => new JsonObject { ["result"] = "UNREADABLE", ["files"] = JsonArrays.Of(u.Refs.Select(r => (JsonNode)r.Value)) },
            SendOfferResult.ConnectFailed f => new JsonObject { ["result"] = "CONNECT_FAILED", ["failure"] = Names.Of(f.Failure) },
            var other => new JsonObject { ["result"] = other.ToString() },
        };
    }

    private async Task<JsonObject> WaitOfferAsync(Args a)
    {
        var files = Services.Files;
        var list = await AwaitAsync("incoming offer", a, ct => files.Tasks.FirstAsync(l => l.Any(IsNewOffer), ct)).ConfigureAwait(false);
        var v = list.First(IsNewOffer);
        lock (_seenOffers)
        {
            _seenOffers.Add(v.Id);
        }

        return new JsonObject { ["task"] = TaskJson(v) };
    }

    private bool IsNewOffer(TransferTaskView v)
    {
        lock (_seenOffers)
        {
            return v.Task.Direction == Direction.Receive && v.Task.State == TaskState.AwaitingUser && !_seenOffers.Contains(v.Id);
        }
    }

    private async Task<JsonObject> WaitTaskAsync(Args a)
    {
        var id = TransferOf(a);
        var states = a.StrList("states").Select(Names.Parse<TaskState>).ToHashSet();
        var files = Services.Files;
        var list = await AwaitAsync(
            $"task states [{string.Join(",", states.Select(Names.Of))}]",
            a,
            ct => files.Tasks.FirstAsync(l => l.Any(v => v.Id == id && (states.Contains(v.Task.State) || v.Task.State.IsTerminal())), ct),
            () => FindTask(id) is { } t ? TaskJson(t).ToJsonString() : "no task").ConfigureAwait(false);
        var v = list.First(x => x.Id == id);
        if (!states.Contains(v.Task.State))
        {
            throw new CommandError($"task ended in {Names.Of(v.Task.State)}: {TaskJson(v).ToJsonString()}");
        }

        return new JsonObject { ["task"] = TaskJson(v) };
    }

    private async Task<JsonObject> WaitProgressAsync(Args a)
    {
        var id = TransferOf(a);
        var bytes = a.Long("bytes");
        var files = Services.Files;
        var list = await AwaitAsync(
            $"task progress >= {bytes}",
            a,
            ct => files.Tasks.FirstAsync(l => l.Any(v => v.Id == id && (v.Progress.Transferred >= bytes || v.Task.State.IsTerminal())), ct),
            () => FindTask(id) is { } t ? TaskJson(t).ToJsonString() : "no task").ConfigureAwait(false);
        var v = list.First(x => x.Id == id);
        if (v.Progress.Transferred < bytes)
        {
            throw new CommandError($"task ended in {Names.Of(v.Task.State)} before {bytes} bytes: {TaskJson(v).ToJsonString()}");
        }

        return new JsonObject { ["task"] = TaskJson(v) };
    }

    private TransferTaskView? FindTask(TransferId id) => Services.Files.Tasks.Value.FirstOrDefault(v => v.Id == id);

    private static JsonObject TaskJson(TransferTaskView v) => new()
    {
        ["transferId"] = v.Id.Value.ToHex(),
        ["direction"] = Names.Of(v.Task.Direction),
        ["state"] = Names.Of(v.Task.State),
        ["interrupt"] = v.Task.Interrupt is { } i ? Names.Of(i.Reason) : null,
        ["interruptDetail"] = v.Task.Interrupt?.Detail,
        ["transferred"] = v.Progress.Transferred,
        ["total"] = v.Progress.Total,
        ["files"] = JsonArrays.Of(v.Task.Files.Select(f => (JsonNode)new JsonObject
        {
            ["index"] = f.Index,
            ["name"] = f.OriginalName,
            ["size"] = f.Size,
            ["state"] = Names.Of(f.State),
            ["persisted"] = f.Persisted,
            ["finalName"] = f.FinalName,
            ["fullPath"] = f.FullPath,
            ["sha256"] = f.Sha256?.ToHex(),
        })),
    };

    // ---- 工具 ----

    private static DeviceId PeerOf(Args a) => new(Bytes16.OfHex(a.Str("peer")));

    private static TransferId TransferOf(Args a) => new(Bytes16.OfHex(a.Str("transferId")));

    private static string StoreName(StoreResult r) => r switch
    {
        StoreResult.Ok => "OK",
        StoreResult.Duplicate => "DUPLICATE",
        StoreResult.Failed f => $"FAILED: {f.Detail}",
        _ => r.ToString(),
    };

    /// <summary>在 timeoutMs（默认 30 s）内等待 <paramref name="block"/> 完成；超时时报告 <paramref name="state"/> 给出的当前状态。</summary>
    private static async Task<T> AwaitAsync<T>(string what, Args a, Func<CancellationToken, Task<T>> block, Func<string>? state = null)
    {
        var ms = a.Long("timeoutMs", DefaultTimeoutMs);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(ms));
        try
        {
            return await block(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new CommandError($"timeout after {ms} ms waiting for {what}; current: {state?.Invoke()}");
        }
    }

    private void Emit(JsonObject o) => EmitLine(o.ToJsonString());

    private void EmitLine(string text)
    {
        lock (_outGate)
        {
            _out.Write(text);
            _out.Write('\n');
            _out.Flush();
        }
    }

    private void Log(string message)
    {
        lock (_logGate)
        {
            try
            {
                _log.Write($"{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff} {message}\n");
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static string Truncate(string s) => s.Length <= LogLimit ? s : s[..LogLimit];
}

/// <summary>命令失败：作为 {"ok":false,"error":...} 返回给场景脚本。</summary>
internal sealed class CommandError(string message) : Exception(message);

/// <summary>命令参数的读取（缺少或类型不符时抛出 <see cref="CommandError"/>）。</summary>
internal sealed class Args(JsonObject m)
{
    public bool Has(string name) => m[name] is not null;

    public string? StrOrNull(string name) => m[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public string Str(string name) =>
        m[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new CommandError($"missing string argument '{name}'");

    public long Long(string name) =>
        m[name] is JsonValue v && v.TryGetValue<long>(out var l) ? l : throw new CommandError($"missing number argument '{name}'");

    public long Long(string name, long fallback) => m[name] is JsonValue v && v.TryGetValue<long>(out var l) ? l : fallback;

    public bool Bool(string name, bool fallback) => m[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    public IReadOnlyList<string> StrList(string name) =>
        m[name] is JsonArray arr
            ? [.. arr.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new CommandError($"'{name}' must be a list of strings"))]
            : throw new CommandError($"missing list argument '{name}'");
}

/// <summary>枚举与失败原因的输出名称：与 Kotlin 侧一致的大写下划线形式。</summary>
internal static class Names
{
    public static string Of<TEnum>(TEnum value)
        where TEnum : struct, Enum => UpperSnake(value.ToString());

    public static string Of(OpenFailure f)
    {
        var name = UpperSnake(f.GetType().Name);
        return f is OpenFailure.VersionIncompatible v ? $"{name}({v.Local},{v.Remote})" : name;
    }

    public static TEnum Parse<TEnum>(string name)
        where TEnum : struct, Enum
    {
        foreach (var e in Enum.GetValues<TEnum>())
        {
            if (UpperSnake(e.ToString()) == name)
            {
                return e;
            }
        }

        throw new CommandError($"unknown {typeof(TEnum).Name} '{name}'");
    }

    public static string UpperSnake(string s)
    {
        var sb = new StringBuilder(s.Length + 4);
        for (var i = 0; i < s.Length; i++)
        {
            if (i > 0 && char.IsUpper(s[i]))
            {
                sb.Append('_');
            }

            sb.Append(char.ToUpperInvariant(s[i]));
        }

        return sb.ToString();
    }
}

/// <summary>由节点序列构造 JsonArray。</summary>
internal static class JsonArrays
{
    public static JsonArray Of(IEnumerable<JsonNode?> items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            arr.Add(item);
        }

        return arr;
    }
}
