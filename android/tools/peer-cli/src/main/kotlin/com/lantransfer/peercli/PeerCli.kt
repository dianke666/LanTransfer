package com.lantransfer.peercli

import com.lantransfer.domain.AddressRules
import com.lantransfer.domain.DeviceEntry
import com.lantransfer.domain.DeviceIdentity
import com.lantransfer.domain.Direction
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.FsProfile
import com.lantransfer.domain.Settings
import com.lantransfer.domain.SourceRef
import com.lantransfer.domain.TaskState
import com.lantransfer.domain.TextKey
import com.lantransfer.domain.TextStatus
import com.lantransfer.engine.EngineHost
import com.lantransfer.engine.EnginePorts
import com.lantransfer.engine.EngineServices
import com.lantransfer.engine.OpenFailure
import com.lantransfer.engine.PairingNotice
import com.lantransfer.engine.PairingOutcome
import com.lantransfer.engine.PairingUiState
import com.lantransfer.engine.QrScreenState
import com.lantransfer.engine.RequestId
import com.lantransfer.engine.ResumeResult
import com.lantransfer.engine.SendCheck
import com.lantransfer.engine.SendOfferResult
import com.lantransfer.engine.SessionEvent
import com.lantransfer.engine.StartResult
import com.lantransfer.engine.Target
import com.lantransfer.engine.TransferTaskView
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.engine.ports.SystemClock
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.DeviceType
import com.lantransfer.protocol.MessageId
import com.lantransfer.protocol.SessionCloseReason
import com.lantransfer.protocol.TransferId
import com.lantransfer.protocol.X25519KeyPair
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineExceptionHandler
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.BufferedReader
import java.io.FileDescriptor
import java.io.FileOutputStream
import java.io.InputStreamReader
import java.io.OutputStreamWriter
import java.io.Writer
import java.nio.ByteBuffer
import java.nio.charset.CharacterCodingException
import java.nio.charset.CodingErrorAction
import java.nio.charset.StandardCharsets
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.Paths
import java.nio.file.StandardOpenOption
import java.security.MessageDigest
import java.time.LocalDateTime
import kotlin.system.exitProcess

// 控制接口（与 .NET PeerCli 相同，见 interop-tests/README.md）：每行一个 JSON 对象。
// 请求 {"id":N,"cmd":"...",...}；回复 {"id":N,"ok":true,...} 或 {"id":N,"ok":false,"error":"..."}。
// 启动成功后先输出 {"event":"ready",...}。每个请求在单独的协程里处理，等待类命令不阻塞其他命令。

internal class PeerCli(private val options: Options) {
    private val work: Path = options.work
    private val receiveDir: Path = work.resolve("received")
    private val textsDir: Path = work.resolve("texts")
    private val logWriter: Writer
    private val out = OutputStreamWriter(FileOutputStream(FileDescriptor.out), StandardCharsets.US_ASCII)
    private val outLock = Any()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default + CoroutineExceptionHandler { _, e -> log("uncaught: $e") })

    private val control = NetControl()
    private val network = VirtualNetworkMonitor(options.address)
    private val identity = DeviceIdentity(
        DeviceId(Bytes16.of(SecureRng.nextBytes(16))),
        X25519KeyPair.fromPrivateKey(SecureRng.nextBytes(32)),
        options.name,
    )
    private val trust = MemoryTrustStore()
    private val sources = PathSourceFiles()
    private val host: EngineHost

    /** 配对结束提示（按到达顺序）与已被 waitPairingNotice 取走的数量。 */
    private val pairingNotices = MutableStateFlow<List<PairingNotice.Finished>>(emptyList())
    private var pairingNoticeCursor = 0
    private val pairingNoticeLock = Any()

    /** 已由 waitOffer 返回过的接收任务。 */
    private val seenOffers = HashSet<TransferId>()

    private val qrState = MutableStateFlow<QrScreenState?>(null)
    private var qrJob: Job? = null
    private val qrLock = Any()

    init {
        Files.createDirectories(receiveDir)
        Files.createDirectories(textsDir)
        logWriter = Files.newBufferedWriter(work.resolve("peer.log"), StandardCharsets.UTF_8, StandardOpenOption.CREATE, StandardOpenOption.APPEND)
        val db = MemoryDatabase { System.currentTimeMillis() }
        val ports = EnginePorts(
            transport = MappedTransport(options.address, control),
            network = network,
            identity = MemoryIdentityStore(identity),
            trust = trust,
            history = MemoryHistoryStore(db),
            tasks = MemoryTaskStore(db),
            settings = MemorySettingsStore(Settings(receiveDirectory = DirRef.Path(receiveDir.toString()))),
            storage = DirectoryReceiveStorage(receiveDir, FsProfile.ANDROID),
            sources = sources,
            textCache = DirectoryTextCache(work.resolve("cache").resolve("outgoing-text")),
            clipboard = MemoryClipboard(),
            notifier = LoggingNotifier(::log),
            lifecycle = ForegroundLifecycle,
            clock = SystemClock,
            rng = SecureRng,
        )
        host = EngineHost(ports, DeviceType.ANDROID, FsProfile.ANDROID, scope, Dispatchers.IO)
    }

    private val services: EngineServices get() = host.services.value ?: throw CommandError("engine not started")

    suspend fun run(): Int {
        val port = when (val r = host.startNetworking()) {
            is StartResult.Running -> r.port
            else -> {
                emit(mapOf("event" to "fatal", "error" to "startNetworking: $r"))
                return 1
            }
        }
        observe(services)
        log("started: device=${identity.deviceId.value.toHex()} address=${options.address} port=$port")
        emit(
            mapOf(
                "event" to "ready",
                "engine" to "jvm",
                "deviceId" to identity.deviceId.value.toHex(),
                "publicKey" to identity.keyPair.publicKey.toHex(),
                "deviceType" to DeviceType.ANDROID.name,
                "name" to options.name,
                "address" to options.address.toString(),
                "port" to port,
                "receiveDir" to receiveDir.toString(),
            ),
        )
        withContext(Dispatchers.IO) {
            val reader = BufferedReader(InputStreamReader(System.`in`, StandardCharsets.UTF_8))
            while (true) {
                val line = reader.readLine() ?: break
                if (line.isBlank()) continue
                scope.launch { handleLine(line) }
            }
        }
        log("stdin closed, shutting down")
        host.shutdownNetworking(SessionCloseReason.APP_EXIT)
        closeLog()
        return 0
    }

    /** 记录会话事件与各服务的提示，便于定位失败。 */
    private fun observe(g: EngineServices) {
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            g.pairing.notices.collect { n ->
                log("pairing notice: $n")
                if (n is PairingNotice.Finished) pairingNotices.value = pairingNotices.value + n
            }
        }
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            g.sessions.events.collect { e ->
                when (e) {
                    is SessionEvent.Opened -> log("session opened: ${e.session}")
                    is SessionEvent.Closed -> log("session closed: ${e.session} reason=${e.reason}")
                }
            }
        }
        scope.launch(start = CoroutineStart.UNDISPATCHED) { g.sessions.inboundFailures.collect { log("inbound failure: $it") } }
        scope.launch(start = CoroutineStart.UNDISPATCHED) { g.text.notices.collect { log("text notice: $it") } }
        scope.launch(start = CoroutineStart.UNDISPATCHED) { g.files.notices.collect { log("transfer notice: $it") } }
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            var last = emptyMap<TransferId, String>()
            g.files.tasks.collect { list ->
                val now = list.associate { it.id to "${it.task.state}/${it.task.interrupt?.reason}" }
                for ((id, s) in now) if (last[id] != s) log("task ${id.value.toHex()} -> $s")
                last = now
            }
        }
    }

    private suspend fun handleLine(line: String) {
        var id: Any? = null
        val reply: Map<String, Any?> = try {
            val req = Json.parse(line) as? Map<*, *> ?: throw CommandError("request must be a JSON object")
            @Suppress("UNCHECKED_CAST")
            val m = req as Map<String, Any?>
            id = m["id"]
            val cmd = m["cmd"] as? String ?: throw CommandError("missing 'cmd'")
            log("<- ${line.take(LOG_LIMIT)}")
            linkedMapOf<String, Any?>("id" to id, "ok" to true) + execute(cmd, Args(m))
        } catch (e: CancellationException) {
            throw e
        } catch (e: CommandError) {
            mapOf("id" to id, "ok" to false, "error" to e.message)
        } catch (e: JsonError) {
            mapOf("id" to id, "ok" to false, "error" to "bad request: ${e.message}")
        } catch (e: Exception) {
            log("command failed: ${e.stackTraceToString()}")
            mapOf("id" to id, "ok" to false, "error" to e.toString())
        }
        val text = Json.write(reply)
        log("-> ${text.take(LOG_LIMIT)}")
        emitLine(text)
    }

    private suspend fun execute(cmd: String, a: Args): Map<String, Any?> = when (cmd) {
        "info" -> mapOf("deviceId" to identity.deviceId.value.toHex(), "port" to host.listenPort)
        "qrShow" -> qrShow(a)
        "qrHide" -> qrHide()
        "qrScan" -> outcome(services.pairing.pairByQr(a.str("text")))
        "pair" -> {
            // device：点选配对（地址取自发现到的设备列表）；否则按 address / port 手动连接
            val target = a.strOrNull("device")?.let { Target.Device(DeviceId(Bytes16.ofHex(it))) }
                ?: Target.Address(AddressRules.parseIpv4(a.str("address")) ?: throw CommandError("bad address"), a.long("port").toInt())
            outcome(services.pairing.pair(target, a.bool("force", false)))
        }
        "devices" -> mapOf("status" to services.discovery.status.value.toString(), "devices" to services.discovery.devices.value.map(::deviceJson))
        "waitDevice" -> {
            val id = DeviceId(Bytes16.ofHex(a.str("deviceId")))
            val e = await("discovered device", a, { services.discovery.status.value.toString() }) {
                services.discovery.devices.first { list -> list.any { it.deviceId == id } }.first { it.deviceId == id }
            }
            mapOf("device" to deviceJson(e))
        }
        "waitPairing" -> waitPairing(a)
        "respondPairing" -> {
            services.pairing.respond(RequestId(a.long("requestId")), a.bool("accept", true))
            emptyMap()
        }
        "waitPairingNotice" -> waitPairingNotice(a)
        "trusted" -> mapOf("devices" to trust.all().map { d ->
            mapOf(
                "deviceId" to d.deviceId.value.toHex(),
                "name" to d.displayName,
                "deviceType" to d.deviceType.name,
                "publicKey" to d.publicKey.toHex(),
                "autoAccept" to d.autoAccept,
                "lastAddress" to d.lastAddress?.toString(),
                "lastPort" to d.lastPort,
            )
        })
        "unpair" -> mapOf("store" to storeName(services.pairing.unpair(peerOf(a))))
        "sessions" -> mapOf("peers" to services.sessions.sessions.value.keys.map { it.value.toHex() })
        "waitSession" -> {
            val peer = peerOf(a)
            val open = a.bool("open", true)
            await("session open=$open", a) { services.sessions.sessions.first { (peer in it) == open } }
            emptyMap()
        }
        "sendText" -> sendText(a)
        "waitText" -> waitText(a)
        "waitReceivedTexts" -> waitReceivedTexts(a)
        "sendFiles" -> sendFiles(a)
        "waitOffer" -> waitOffer(a)
        "accept" -> {
            services.files.accept(transferOf(a))
            emptyMap()
        }
        "reject" -> {
            services.files.reject(transferOf(a))
            emptyMap()
        }
        "cancel" -> {
            services.files.cancel(transferOf(a))
            emptyMap()
        }
        "resume" -> when (val r = services.files.resume(transferOf(a))) {
            ResumeResult.Started -> mapOf("result" to "STARTED")
            ResumeResult.NotResumable -> mapOf("result" to "NOT_RESUMABLE")
            is ResumeResult.ConnectFailed -> mapOf("result" to "CONNECT_FAILED", "failure" to failureName(r.failure))
        }
        "task" -> mapOf("task" to (findTask(transferOf(a))?.let(::taskJson) ?: throw CommandError("no such task")))
        "waitTask" -> waitTask(a)
        "waitProgress" -> waitProgress(a)
        "throttle" -> {
            control.bytesPerSec = a.long("bytesPerSec")
            emptyMap()
        }
        "dropConnections" -> mapOf("closed" to control.dropAll())
        "netStats" -> {
            val stats = mapOf("bytesRead" to control.bytesRead.get(), "bytesWritten" to control.bytesWritten.get())
            if (a.bool("reset", false)) {
                control.bytesRead.set(0)
                control.bytesWritten.set(0)
            }
            stats
        }
        "shutdown" -> {
            host.shutdownNetworking(SessionCloseReason.APP_EXIT)
            scope.launch {
                delay(200)
                closeLog()
                exitProcess(0)
            }
            emptyMap()
        }
        else -> throw CommandError("unknown command '$cmd'")
    }

    // ---- 配对 ----

    private suspend fun qrShow(a: Args): Map<String, Any?> {
        synchronized(qrLock) {
            if (qrJob == null) {
                qrJob = scope.launch { services.pairing.qrScreen().collect { qrState.value = it } }
            }
        }
        val s = await("QR screen", a) { qrState.filterNotNull().first { it is QrScreenState.Showing } } as QrScreenState.Showing
        return mapOf("text" to s.text)
    }

    private fun qrHide(): Map<String, Any?> {
        synchronized(qrLock) {
            qrJob?.cancel()
            qrJob = null
            qrState.value = null
        }
        return emptyMap()
    }

    private suspend fun waitPairing(a: Args): Map<String, Any?> {
        val want = a.str("state")
        val s = await("pairing state $want", a, { services.pairing.state.value.toString() }) {
            services.pairing.state.first { s ->
                when (want) {
                    "REQUEST" -> s is PairingUiState.Request && s.sas != null
                    "SHOWING_CODE" -> s is PairingUiState.ShowingCode
                    "IDLE" -> s is PairingUiState.Idle
                    else -> throw CommandError("unknown pairing state '$want'")
                }
            }
        }
        return when (s) {
            is PairingUiState.Request -> mapOf("state" to want, "requestId" to s.id.value, "sas" to s.sas, "peerId" to s.peer.deviceId.value.toHex(), "peerName" to s.peer.displayName)
            is PairingUiState.ShowingCode -> mapOf("state" to want, "sas" to s.sas, "peerId" to s.peer.deviceId.value.toHex(), "peerName" to s.peer.displayName)
            else -> mapOf("state" to want)
        }
    }

    /** 下一条（[role] 给出时为该角色的下一条）尚未取走的配对结束提示；它之前的提示一并视为已取走。 */
    private suspend fun waitPairingNotice(a: Args): Map<String, Any?> {
        val role = a.strOrNull("role")
        val from = synchronized(pairingNoticeLock) { pairingNoticeCursor }
        fun index(list: List<PairingNotice.Finished>) = (from until list.size).firstOrNull { role == null || list[it].done.role.name == role }
        val n = await("pairing notice${role?.let { " ($it)" } ?: ""}", a) {
            val list = pairingNotices.first { index(it) != null }
            val i = index(list)!!
            synchronized(pairingNoticeLock) { pairingNoticeCursor = maxOf(pairingNoticeCursor, i + 1) }
            list[i]
        }
        return mapOf("result" to n.done.result.name, "role" to n.done.role.name, "peerId" to n.done.peer.value.toHex(), "failure" to n.failure?.let(::failureName))
    }

    private fun outcome(o: PairingOutcome): Map<String, Any?> = when (o) {
        is PairingOutcome.Done -> mapOf("result" to o.result.name, "failure" to o.failure?.let(::failureName))
        is PairingOutcome.AlreadyTrusted -> mapOf("result" to "ALREADY_TRUSTED")
        PairingOutcome.Busy -> mapOf("result" to "BUSY")
        is PairingOutcome.InvalidQr -> mapOf("result" to "INVALID_QR", "failure" to o.error.name)
    }

    private fun deviceJson(e: DeviceEntry): Map<String, Any?> = linkedMapOf(
        "deviceId" to e.deviceId.value.toHex(),
        "name" to e.announcement.displayName,
        "deviceType" to e.announcement.deviceType.name,
        "version" to "${e.announcement.version.major}.${e.announcement.version.minor}",
        "address" to e.ip.toString(),
        "port" to e.announcement.port,
        "trusted" to e.trusted,
    )

    // ---- 文字 ----

    private suspend fun sendText(a: Args): Map<String, Any?> {
        val bytes = Files.readAllBytes(Paths.get(a.str("file")))
        val text = try {
            StandardCharsets.UTF_8.newDecoder()
                .onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT)
                .decode(ByteBuffer.wrap(bytes))
                .toString()
        } catch (e: CharacterCodingException) {
            throw CommandError("text file is not valid UTF-8: $e")
        }
        return when (val r = services.text.send(peerOf(a), text)) {
            is SendCheck.Sent -> mapOf("result" to "SENT", "messageId" to r.id.value.toHex())
            SendCheck.Empty -> mapOf("result" to "EMPTY")
            SendCheck.HasUnpairedSurrogate -> mapOf("result" to "HAS_UNPAIRED_SURROGATE")
            is SendCheck.TooLong -> mapOf("result" to "TOO_LONG", "bytes" to r.utf8Bytes)
        }
    }

    private suspend fun waitText(a: Args): Map<String, Any?> {
        val peer = peerOf(a)
        val key = TextKey(peer, MessageId(Bytes16.ofHex(a.str("messageId"))))
        val want = TextStatus.valueOf(a.str("status"))
        val conv = services.text.conversation(peer)
        val item = await("text status $want", a, { conv.value.firstOrNull { it.key == key }?.status.toString() }) {
            conv.first { list -> list.any { it.key == key && (it.status == want || it.status == TextStatus.FAILED) } }.first { it.key == key }
        }
        if (item.status != want) throw CommandError("text ${a.str("messageId")} ended in ${item.status}")
        return mapOf("status" to item.status.name)
    }

    private suspend fun waitReceivedTexts(a: Args): Map<String, Any?> {
        val peer = peerOf(a)
        val count = a.long("count").toInt()
        val conv = services.text.conversation(peer)
        val received = await("$count received texts", a, { "${conv.value.count { it.direction == Direction.RECEIVE }} received" }) {
            conv.first { list -> list.count { it.direction == Direction.RECEIVE } >= count }.filter { it.direction == Direction.RECEIVE }
        }
        return mapOf("texts" to received.map { t ->
            val utf8 = t.text.toByteArray(StandardCharsets.UTF_8)
            val file = textsDir.resolve("${t.key.messageId.value.toHex()}.txt")
            Files.write(file, utf8)
            mapOf("messageId" to t.key.messageId.value.toHex(), "status" to t.status.name, "bytes" to utf8.size, "sha256" to sha256Hex(utf8), "file" to file.toString())
        })
    }

    // ---- 文件 ----

    private suspend fun sendFiles(a: Args): Map<String, Any?> {
        val files = a.strList("files")
        // names（可选）：与 files 一一对应，作为 FILE_OFFER 中的文件名
        if (a.has("names")) {
            val names = a.strList("names")
            if (names.size != files.size) throw CommandError("'names' must match 'files'")
            files.zip(names).forEach { (f, n) -> sources.advertisedNames[f] = n }
        }
        return sendOffer(a, files)
    }

    private suspend fun sendOffer(a: Args, files: List<String>): Map<String, Any?> = when (val r = services.files.send(peerOf(a), files.map { SourceRef(it) })) {
        is SendOfferResult.Sent -> mapOf("result" to "SENT", "transferId" to r.id.value.toHex())
        SendOfferResult.Empty -> mapOf("result" to "EMPTY")
        SendOfferResult.TooMany -> mapOf("result" to "TOO_MANY")
        is SendOfferResult.Unreadable -> mapOf("result" to "UNREADABLE", "files" to r.refs.map { it.value })
        is SendOfferResult.ConnectFailed -> mapOf("result" to "CONNECT_FAILED", "failure" to failureName(r.failure))
    }

    private suspend fun waitOffer(a: Args): Map<String, Any?> {
        val v = await("incoming offer", a) {
            services.files.tasks.first { list -> list.any { isNewOffer(it) } }.first { isNewOffer(it) }
        }
        synchronized(seenOffers) { seenOffers += v.id }
        return mapOf("task" to taskJson(v))
    }

    private fun isNewOffer(v: TransferTaskView): Boolean =
        v.task.direction == Direction.RECEIVE && v.task.state == TaskState.AWAITING_USER && synchronized(seenOffers) { v.id !in seenOffers }

    private suspend fun waitTask(a: Args): Map<String, Any?> {
        val id = transferOf(a)
        val states = a.strList("states").map { TaskState.valueOf(it) }.toSet()
        val v = await("task states $states", a, { findTask(id)?.let { Json.write(taskJson(it)) } ?: "no task" }) {
            services.files.tasks.first { list -> list.any { it.id == id && (it.task.state in states || it.task.state.isTerminal) } }.first { it.id == id }
        }
        if (v.task.state !in states) throw CommandError("task ended in ${v.task.state}: ${Json.write(taskJson(v))}")
        return mapOf("task" to taskJson(v))
    }

    private suspend fun waitProgress(a: Args): Map<String, Any?> {
        val id = transferOf(a)
        val bytes = a.long("bytes")
        val v = await("task progress >= $bytes", a, { findTask(id)?.let { Json.write(taskJson(it)) } ?: "no task" }) {
            services.files.tasks.first { list -> list.any { it.id == id && (it.progress.transferred >= bytes || it.task.state.isTerminal) } }.first { it.id == id }
        }
        if (v.progress.transferred < bytes) throw CommandError("task ended in ${v.task.state} before $bytes bytes: ${Json.write(taskJson(v))}")
        return mapOf("task" to taskJson(v))
    }

    private fun findTask(id: TransferId): TransferTaskView? = services.files.tasks.value.firstOrNull { it.id == id }

    private fun taskJson(v: TransferTaskView): Map<String, Any?> = linkedMapOf(
        "transferId" to v.id.value.toHex(),
        "direction" to v.task.direction.name,
        "state" to v.task.state.name,
        "interrupt" to v.task.interrupt?.reason?.name,
        "interruptDetail" to v.task.interrupt?.detail,
        "transferred" to v.progress.transferred,
        "total" to v.progress.total,
        "files" to v.task.files.map { f ->
            linkedMapOf(
                "index" to f.index,
                "name" to f.originalName,
                "size" to f.size,
                "state" to f.state.name,
                "persisted" to f.persisted,
                "finalName" to f.finalName,
                "fullPath" to f.fullPath,
                "sha256" to f.sha256?.toHex(),
            )
        },
    )

    // ---- 工具 ----

    private fun peerOf(a: Args) = DeviceId(Bytes16.ofHex(a.str("peer")))

    private fun transferOf(a: Args) = TransferId(Bytes16.ofHex(a.str("transferId")))

    /** 在 timeoutMs（默认 30 s）内等待 [block] 完成；超时时报告 [state] 给出的当前状态。 */
    private suspend fun <T : Any> await(what: String, a: Args, state: () -> String = { "" }, block: suspend () -> T): T =
        withTimeoutOrNull(a.long("timeoutMs", DEFAULT_TIMEOUT_MS)) { block() }
            ?: throw CommandError("timeout after ${a.long("timeoutMs", DEFAULT_TIMEOUT_MS)} ms waiting for $what; current: ${state()}")

    private fun emit(m: Map<String, Any?>) = emitLine(Json.write(m))

    private fun emitLine(text: String) {
        synchronized(outLock) {
            out.write(text)
            out.write("\n")
            out.flush()
        }
    }

    private fun log(msg: String) {
        synchronized(logWriter) {
            runCatching {
                logWriter.write("${LocalDateTime.now()} $msg\n")
                logWriter.flush()
            }
        }
    }

    private fun closeLog() {
        synchronized(logWriter) { runCatching { logWriter.close() } }
    }

    private companion object {
        const val DEFAULT_TIMEOUT_MS = 30_000L
        const val LOG_LIMIT = 400

        fun sha256Hex(b: ByteArray): String = MessageDigest.getInstance("SHA-256").digest(b).joinToString("") { "%02x".format(it) }

        /** OpenFailure 的名称（与 .NET 端一致的大写下划线形式），例如 NotTrusted → NOT_TRUSTED。 */
        fun failureName(f: OpenFailure): String {
            val base = upperSnake(f::class.simpleName ?: "Unknown")
            return if (f is OpenFailure.VersionIncompatible) "$base(${f.local},${f.remote})" else base
        }

        fun upperSnake(s: String): String = buildString {
            s.forEachIndexed { i, c ->
                if (i > 0 && c.isUpperCase()) append('_')
                append(c.uppercaseChar())
            }
        }

        fun storeName(r: StoreResult): String = when (r) {
            StoreResult.Ok -> "OK"
            StoreResult.Duplicate -> "DUPLICATE"
            is StoreResult.Failed -> "FAILED: ${r.detail}"
        }
    }
}
