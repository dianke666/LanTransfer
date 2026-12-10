import CryptoKit
import Foundation
import LanTransferDomain
import LanTransferProtocol

/// 接收待确认文件任务项（多个并发 Offer 排队展示）。
public struct PendingIncomingOffer: Identifiable, Hashable, Sendable {
    public var id: TransferId { transferId }
    public let transferId: TransferId
    public let peer: DeviceId
    public let peerName: String
    public let files: [FileEntry]
    public let totalSize: Int64

    public init(transferId: TransferId, peer: DeviceId, peerName: String, files: [FileEntry], totalSize: Int64) {
        self.transferId = transferId
        self.peer = peer
        self.peerName = peerName
        self.files = files
        self.totalSize = totalSize
    }
}

public enum SendFilesResult: Hashable, Sendable {
    case started(TransferId)
    case empty
    case tooManyFiles
    case foldersNotSupported
    case unreadable(detail: String)
    case connectFailed(OpenFailure)
}

/// 文件传输核心引擎（actor）：驱动 `TransferReducer`，负责 64 KiB 分片流式读写、SHA-256 校验、断点续传、取消清理与防熄屏管理。
public actor FileTransferEngine {
    private static let ackStepBytes: Int64 = 256 * 1024
    private static let ackIntervalMs: Int64 = 200
    /// 每个任务未确认数据的上限（C1.13）。
    private static let windowBytes: Int64 = 4 * 1024 * 1024
    /// 只有进度变化时 persisted / last_write_at 的最短写库间隔（M2）；状态变化立即写库。
    private static let saveIntervalMs: Int64 = 1_000
    /// 只有进度变化时快照的最短发布间隔（并发模型：250 ms）；状态变化立即发布。
    private static let publishIntervalMs: Int64 = 250
    /// 续传各步（等待对方的 RESUME_STATE / RESUME_PLAN）的时限，与 Android / Windows 的 resumeStepMs 一致。
    private static let resumeStepMs: Int64 = 30_000
    /// 估算对方重算临时文件前缀哈希的速度，用于延长发送方等待 RESUME_STATE 的时限（与 Android / Windows 一致）。
    private static let prefixHashBytesPerSec: Int64 = 16 * 1024 * 1024
    /// 内存中最多保留的已结束任务数（T6）：更早结束的任务移出内存，会话界面从 TaskStore 读取。
    private static let settledKept = 200
    /// 每个对端记下的通知键数上限（R7）。
    private static let notifiedKeysPerPeer = 500

    private let sessionManager: SessionManager
    private let receiveStorage: any ReceiveStorage
    private let sourceFiles: any SourceFiles
    private let taskStore: any TaskStore
    private let trustStore: any TrustStore
    private let settingsStore: any SettingsStore
    private let notifier: any Notifier
    private let lifecycle: any AppLifecycle
    private let clock: any ClockPort
    private let rng: any RngPort

    private var tasks: [TransferId: TransferTask] = [:]
    private var incomingOfferQueue: [PendingIncomingOffer] = []
    private var progressCalculators: [TransferId: ProgressCalculator] = [:]
    private var progressSnapshots: [TransferId: TransferProgress] = [:]
    private var offerTimers: [TransferId: Task<Void, Never>] = [:]
    private var sendLoops: [TransferId: Task<Void, Never>] = [:]
    /// 发送循环在 4 MiB 窗口已满时等待 FILE_ACK 的挂起点。
    private var windowWaiters: [TransferId: CheckedContinuation<Void, Never>] = [:]
    /// 正在进行的校验与提交（续传前需要等它结束再读取文件列表）。
    private var verifyTasks: [TransferId: Task<Void, Never>] = [:]
    /// 每个 verifyTasks 条目的序号：校验任务结束时只移除自己登记的那一条（SC3）。
    private var verifySeqs: [TransferId: Int64] = [:]
    private var nextVerifySeq: Int64 = 1
    /// 每个对端最近发出过的任务 / 文件通知（R7）：任务移出内存时不清除，删除会话时全部撤销。
    private var notifiedKeys: [DeviceId: [NotifyKey]] = [:]
    /// 续传等待对方应答的计时（RESUMING 期间）。
    private var resumeTimers: [TransferId: Task<Void, Never>] = [:]
    private var openWriters: [TransferId: (fileIndex: Int, writer: any TempWriter, lastAckBytes: Int64, lastAckMono: Int64)] = [:]
    private var lastSaved: [TransferId: TransferTask] = [:]
    private var lastSavedAtMono: [TransferId: Int64] = [:]
    private var publishScheduled = false
    private var reportedTransferActive: Bool?

    private var onTasksChanged: (@Sendable () async -> Void)?
    private var onNotice: (@Sendable (EngineNotice) async -> Void)?
    private var onRecordsChanged: (@Sendable () async -> Void)?

    public init(
        sessionManager: SessionManager,
        receiveStorage: any ReceiveStorage,
        sourceFiles: any SourceFiles,
        taskStore: any TaskStore,
        trustStore: any TrustStore,
        settingsStore: any SettingsStore,
        notifier: any Notifier,
        lifecycle: any AppLifecycle,
        clock: any ClockPort,
        rng: any RngPort
    ) {
        self.sessionManager = sessionManager
        self.receiveStorage = receiveStorage
        self.sourceFiles = sourceFiles
        self.taskStore = taskStore
        self.trustStore = trustStore
        self.settingsStore = settingsStore
        self.notifier = notifier
        self.lifecycle = lifecycle
        self.clock = clock
        self.rng = rng
    }

    /// onTasksChanged：任务快照变化（状态变化立即调用，只有进度变化时最多每 250 ms 调用一次）。
    /// onRecordsChanged：任务的状态或文件结构发生变化（历史记录需要重新读取）时调用。
    public func configure(
        onTasksChanged: @escaping @Sendable () async -> Void,
        onNotice: @escaping @Sendable (EngineNotice) async -> Void,
        onRecordsChanged: (@Sendable () async -> Void)? = nil
    ) {
        self.onTasksChanged = onTasksChanged
        self.onNotice = onNotice
        self.onRecordsChanged = onRecordsChanged
    }

    public func allTasks() -> [TransferTask] {
        Array(tasks.values).sorted { $0.recordedAt.utcMs > $1.recordedAt.utcMs }
    }

    public func currentIncomingOffers() -> [PendingIncomingOffer] {
        incomingOfferQueue
    }

    public func currentProgress() -> [TransferId: TransferProgress] {
        progressSnapshots
    }

    public func unfinishedCount() -> Int {
        tasks.values.filter { !$0.state.isTerminal }.count
    }

    /// 启动恢复：把上次未正常结束的 RUNNING/RESUMING 转为 INTERRUPTED(APP_KILLED)，并清理超过 24 h 的孤立临时文件。
    public func restoreAndCleanup() async {
        let loaded = await taskStore.unfinished()
        for t in loaded {
            let step = TransferReducer.reduce(t, .restored)
            var updated = step.state
            updated.updatedAtUtcMs = clock.wallMs()
            tasks[updated.transferId] = updated
            if updated.state != t.state {
                await persist(updated, force: true)
            } else {
                lastSaved[t.transferId] = t
            }
        }
        let activeIds = Set(tasks.values.filter { $0.state.isActive }.map(\.transferId))
        let temps = await receiveStorage.listTemps()
        let expired = TempFileSelector.select(temps: temps, active: activeIds, nowWall: clock.wallMs())
        for t in expired {
            await receiveStorage.deleteTemp(t.ref)
        }
        await syncActiveTransferLifecycle()
        await onRecordsChanged?()
        await onTasksChanged?()
    }

    /// 发起多文件发送任务。
    public func sendFiles(peer: DeviceId, sources: [SourceRef]) async -> SendFilesResult {
        guard !sources.isEmpty else { return .empty }
        guard sources.count <= ProtocolConstants.maxFilesPerOffer else { return .tooManyFiles }

        var metas: [(SourceRef, SourceMeta)] = []
        for ref in sources {
            switch await sourceFiles.stat(ref) {
            case .failure(let err):
                return .unreadable(detail: err.detail)
            case .success(let meta):
                if meta.isDirectory {
                    return .foldersNotSupported
                }
                metas.append((ref, meta))
            }
        }

        let openRes = await sessionManager.open(target: .device(peer), forcePair: false)
        let session: ActiveSession
        switch openRes {
        case .ok(let s):
            session = s
        case .failed(let f):
            if case .notTrusted(let p) = f {
                await onNotice?(.peerUnpaired(p))
            }
            return .connectFailed(f)
        case .pairing(let pending):
            // 对方已不是可信设备：丢弃得到的配对连接（SC5）
            await pending.connection.close(reason: .local(.normal))
            return .connectFailed(.notTrusted(peer: peer))
        }

        let tid = TransferId(bytes: rng.nextBytes(count: 16))!
        let nowWall = clock.wallMs()
        let recTime = RecordTime(utcMs: nowWall, offsetMin: clock.tzOffsetMinutes())
        let transferFiles = metas.enumerated().map { idx, pair in
            TransferFile(
                transferId: tid,
                index: idx,
                seq: 0,
                originalName: pair.1.name,
                size: pair.1.size,
                mime: pair.1.mime,
                mtime: pair.1.mtime,
                state: .waiting,
                sourceRef: pair.0
            )
        }
        let task = TransferTask(
            transferId: tid,
            peer: peer,
            peerName: session.peer.displayName,
            direction: .send,
            state: .offering,
            recordedAt: recTime,
            updatedAtUtcMs: nowWall,
            files: transferFiles
        )
        tasks[tid] = task
        await persist(task, force: true)

        let wireEntries = metas.map { FileEntry(name: $0.1.name, size: UInt64($0.1.size), mime: $0.1.mime, mtime: $0.1.mtime) }
        await session.connection.send(.fileOffer(transferId: tid, files: wireEntries), priority: .control)
        startOfferTimer(transferId: tid, ms: TransferReducer.senderOfferTimeoutMs)
        await onRecordsChanged?()
        await onTasksChanged?()
        return .started(tid)
    }

    public func respondToOffer(transferId: TransferId, accept: Bool) async {
        incomingOfferQueue.removeAll { $0.transferId == transferId }
        await notifier.cancel(key: .transfer(transferId: transferId))
        guard tasks[transferId] != nil else { return }
        if accept {
            let dir = await settingsStore.current().receiveDir
            let probeStatus = await receiveStorage.probe(dir)
            let usable: Bool
            if probeStatus == .usable {
                usable = await receiveStorage.ensureDirectory(dir)
            } else {
                usable = false
            }
            await apply(transferId: transferId, event: .userAccepted(dir: dir, dirUsable: usable))
        } else {
            await apply(transferId: transferId, event: .userRejected)
        }
    }

    public func cancelTask(transferId: TransferId, reason: TransferCancelReason = .user) async {
        incomingOfferQueue.removeAll { $0.transferId == transferId }
        guard let task = tasks[transferId] else { return }
        let hasSession = await sessionManager.session(for: task.peer) != nil
        await apply(transferId: transferId, event: .localCancel(sessionActive: hasSession, reason: reason))
    }

    public func cancelAllForPeer(_ peer: DeviceId, reason: TransferCancelReason) async {
        let matching = tasks.values.filter { $0.peer == peer && !$0.state.isTerminal }.map(\.transferId)
        for tid in matching {
            await cancelTask(transferId: tid, reason: reason)
        }
    }

    /// 删除会话（设备列表“删除会话”，D8）：对该对端未结束的任务按本机取消处理，然后把该对端的全部任务（含已结束的）移出内存，
    /// 撤销这些任务的通知并删除残留的临时文件。已保存的接收文件保留；调用方随后删除 History_Store 中该对端的记录。
    public func forgetPeer(_ peer: DeviceId) async {
        incomingOfferQueue.removeAll { $0.peer == peer }
        let unfinished = tasks.values.filter { $0.peer == peer && !$0.state.isTerminal }.map(\.transferId)
        for tid in unfinished {
            await cancelTask(transferId: tid, reason: .user)
        }
        let mine = tasks.values.filter { $0.peer == peer }
        var cancelled = Set<NotifyKey>()
        for task in mine {
            let tid = task.transferId
            tasks.removeValue(forKey: tid)
            offerTimers.removeValue(forKey: tid)?.cancel()
            resumeTimers.removeValue(forKey: tid)?.cancel()
            verifyTasks.removeValue(forKey: tid)
            verifySeqs.removeValue(forKey: tid)
            progressSnapshots.removeValue(forKey: tid)
            progressCalculators.removeValue(forKey: tid)
            lastSaved.removeValue(forKey: tid)
            lastSavedAtMono.removeValue(forKey: tid)
            await closeWriter(for: tid)
            await stopSendLoop(tid, peer: peer, dropQueued: true)
            await notifier.cancel(key: .transfer(transferId: tid))
            cancelled.insert(.transfer(transferId: tid))
            for f in task.files {
                await notifier.cancel(key: .file(transferId: tid, index: f.index))
                cancelled.insert(.file(transferId: tid, index: f.index))
                if task.direction == .receive, f.state != .completed, let ref = f.tempRef {
                    await receiveStorage.deleteTemp(ref)
                }
            }
        }
        // 按对端记下的通知（含已移出内存的任务，R7）
        for key in notifiedKeys.removeValue(forKey: peer) ?? [] where !cancelled.contains(key) {
            await notifier.cancel(key: key)
        }
        await syncActiveTransferLifecycle()
        await onRecordsChanged?()
        await onTasksChanged?()
    }

    /// 断点续传：重新建连后交换 `RESUME_REQUEST` -> `RESUME_STATE` -> `RESUME_PLAN`。
    public func resumeTask(transferId: TransferId) async {
        guard let task = tasks[transferId], task.state == .interrupted else { return }
        await apply(transferId: transferId, event: .resumeRequested)

        let openRes = await sessionManager.open(target: .device(task.peer), forcePair: false)
        switch openRes {
        case .ok(let session):
            if task.direction == .send {
                await session.connection.send(.resumeRequest(transferId: transferId), priority: .control)
                startResumeStepTimer(transferId: transferId, ms: stateWaitMs(task))
            } else {
                let states = await buildResumeStates(for: task)
                await session.connection.send(.resumeState(transferId: transferId, files: states), priority: .control)
                startResumeStepTimer(transferId: transferId, ms: Self.resumeStepMs)
            }
        case .failed:
            await apply(transferId: transferId, event: .resumeFailed(reason: .peerUnresponsive))
        case .pairing(let pending):
            // 对方已不是可信设备：丢弃得到的配对连接（SC5）
            await pending.connection.close(reason: .local(.normal))
            await apply(transferId: transferId, event: .resumeFailed(reason: .peerClosed))
        }
    }

    /// 会话建立后主动投递离线期间缓存的取消通知。
    public func handleSessionOpened(_ session: ActiveSession) async {
        let cancels = await taskStore.takePendingCancels(peer: session.peer.deviceId)
        for tid in cancels {
            await session.connection.send(.transferCancel(transferId: tid, reason: .user), priority: .control)
        }
    }

    /// 会话断开时将关联进行中任务转入已中断并保留断点。
    public func handleSessionClosed(peer: DeviceId, reason: CloseReason) async {
        guard let interruptReason = reason.toInterruptReason() else { return }
        let affected = tasks.values.filter { $0.peer == peer && !$0.state.isTerminal }.map(\.transferId)
        for tid in affected {
            await closeWriter(for: tid)
            incomingOfferQueue.removeAll { $0.transferId == tid }
            await apply(transferId: tid, event: .disconnected(reason: interruptReason))
        }
    }

    /// 处理会话上收到的全部文件协议消息。
    public func handleInbound(peer: DeviceId, message: ProtocolMessage) async {
        switch message {
        case .fileOffer(let tid, let files):
            await handleFileOffer(peer: peer, transferId: tid, files: files)
        case .fileOfferReply(let tid, let decision):
            await apply(transferId: tid, event: .offerReplied(decision))
        case .fileChunk(let tid, let fileIndex, let offset, let data):
            await handleFileChunk(transferId: tid, fileIndex: Int(fileIndex), offset: Int64(offset), data: data)
        case .fileEnd(let tid, let fileIndex, let sha256):
            await closeWriter(for: tid)
            await apply(transferId: tid, event: .endReceived(index: Int(fileIndex), sha256: sha256, localNow: clock.localNow()))
        case .fileAck(let tid, let fileIndex, let persisted):
            await apply(transferId: tid, event: .ackReceived(index: Int(fileIndex), persisted: Int64(persisted)))
            updateProgress(transferId: tid)
            // 已确认数据推进：唤醒等待窗口的发送循环
            windowWaiters.removeValue(forKey: tid)?.resume()
        case .fileResult(let tid, let fileIndex, let status, let detail):
            await apply(transferId: tid, event: .resultReceived(index: Int(fileIndex), status: status, detail: detail))
            updateProgress(transferId: tid)
        case .fileReadFailed(let tid, let fileIndex):
            await closeWriter(for: tid)
            await apply(transferId: tid, event: .peerReadFailed(index: Int(fileIndex)))
        case .transferCancel(let tid, let reason):
            await closeWriter(for: tid)
            incomingOfferQueue.removeAll { $0.transferId == tid }
            await apply(transferId: tid, event: .peerCancelled(reason: reason))
        case .resumeRequest(let tid):
            await handleResumeRequest(peer: peer, transferId: tid)
        case .resumeState(let tid, let fileStates):
            await handleResumeState(peer: peer, transferId: tid, states: fileStates)
        case .resumePlan(let tid, let wirePlans):
            let entries = wirePlans.map {
                ResumePlanEntry(
                    index: Int($0.fileIndex),
                    action: $0.action,
                    start: Int64($0.start),
                    size: $0.size.map(Int64.init),
                    mtime: $0.mtime
                )
            }
            if tasks[tid]?.state == .interrupted {
                await apply(transferId: tid, event: .resumeRequested)
            }
            await apply(transferId: tid, event: .resumePlanned(entries))
        default:
            break
        }
    }

    // MARK: - Inbound Handlers

    private func handleFileOffer(peer: DeviceId, transferId: TransferId, files: [FileEntry]) async {
        guard let session = await sessionManager.session(for: peer) else { return }
        let settings = await settingsStore.current()
        let trusted = await trustStore.get(peer)
        let dir = settings.receiveDir
        let dirStatus = await receiveStorage.probe(dir)
        let freeSpace = await receiveStorage.freeSpace(dir)
        let decision = OfferPrecheck.decide(files: files, dir: dirStatus, freeBytes: freeSpace, autoAccept: trusted?.autoAccept ?? false)

        switch decision {
        case .reject(let reply):
            await session.connection.send(.fileOfferReply(transferId: transferId, decision: reply), priority: .control)
            return
        case .autoAccept, .askUser:
            let nowWall = clock.wallMs()
            let recTime = RecordTime(utcMs: nowWall, offsetMin: clock.tzOffsetMinutes())
            let transferFiles = files.enumerated().map { idx, f in
                TransferFile(
                    transferId: transferId,
                    index: idx,
                    seq: 0,
                    originalName: f.name,
                    size: Int64(f.size),
                    mime: f.mime,
                    mtime: f.mtime,
                    state: .waiting
                )
            }
            let task = TransferTask(
                transferId: transferId,
                peer: peer,
                peerName: session.peer.displayName,
                direction: .receive,
                state: .awaitingUser,
                receiveDir: dir,
                recordedAt: recTime,
                updatedAtUtcMs: nowWall,
                files: transferFiles
            )
            tasks[transferId] = task
            await persist(task, force: true)

            if case .autoAccept = decision {
                let ensured = await receiveStorage.ensureDirectory(dir)
                await apply(transferId: transferId, event: .userAccepted(dir: dir, dirUsable: ensured))
            } else {
                let offer = PendingIncomingOffer(
                    transferId: transferId,
                    peer: peer,
                    peerName: session.peer.displayName,
                    files: files,
                    totalSize: OfferPrecheck.totalSize(files: files)
                )
                incomingOfferQueue.append(offer)
                startOfferTimer(transferId: transferId, ms: TransferReducer.receiverOfferTimeoutMs)
                if await lifecycle.isInBackground() {
                    await notifier.notifyRequest(
                        key: .transfer(transferId: transferId),
                        peerName: session.peer.displayName,
                        kind: .fileOffer,
                        fileCount: files.count
                    )
                    rememberNotified(peer: peer, key: .transfer(transferId: transferId))
                }
                await onRecordsChanged?()
                await onTasksChanged?()
            }
        }
    }

    private func handleFileChunk(transferId: TransferId, fileIndex: Int, offset: Int64, data: Data) async {
        guard var task = tasks[transferId],
              task.direction == .receive,
              task.state == .running else {
            return
        }
        guard let pos = task.files.firstIndex(where: { $0.index == fileIndex }) else {
            await closeForViolation(peer: task.peer)
            return
        }
        // 已结束的文件仍在途的数据（例如判定失败、对方读取失败之后）：丢弃
        if task.files[pos].state.isTerminal {
            return
        }
        // 只接受当前文件从已写入位置连续写入的数据块；文件顺序错乱、offset 不连续时按协议错误关闭连接（E3）
        let current = task.files.firstIndex(where: { !$0.state.isTerminal })
        guard pos == current, task.files[pos].state != .verifying, offset == task.files[pos].persisted else {
            await closeForViolation(peer: task.peer)
            return
        }
        let dir = task.receiveDir ?? .default
        let tempRef: TempRef
        if let existing = task.files[pos].tempRef {
            tempRef = existing
        } else {
            let created = await receiveStorage.createTemp(dir: dir, task: transferId, index: fileIndex)
            task.files[pos].tempRef = created
            tasks[transferId] = task
            tempRef = created
        }

        let writer: any TempWriter
        var lastAckBytes: Int64
        var lastAckMono: Int64
        if let open = openWriters[transferId], open.fileIndex == fileIndex {
            writer = open.writer
            lastAckBytes = open.lastAckBytes
            lastAckMono = open.lastAckMono
        } else {
            await closeWriter(for: transferId)
            switch await receiveStorage.openTempForWrite(tempRef, offset: offset) {
            case .failure(let err):
                await apply(transferId: transferId, event: .writeFailed(index: fileIndex, detail: err.detail))
                return
            case .success(let w):
                writer = w
                lastAckBytes = offset
                lastAckMono = clock.monotonicMs()
            }
        }

        if case .failed(let detail) = await writer.write(data) {
            // 刚打开的写入器尚未登记，先登记再关闭，避免泄漏
            openWriters[transferId] = (fileIndex: fileIndex, writer: writer, lastAckBytes: lastAckBytes, lastAckMono: lastAckMono)
            await closeWriter(for: transferId)
            await apply(transferId: transferId, event: .writeFailed(index: fileIndex, detail: detail))
            return
        }

        let newPersisted = offset + Int64(data.count)
        let nowMono = clock.monotonicMs()
        if (newPersisted - lastAckBytes) >= Self.ackStepBytes || (nowMono - lastAckMono) >= Self.ackIntervalMs {
            if let session = await sessionManager.session(for: task.peer) {
                await session.connection.send(
                    .fileAck(transferId: transferId, fileIndex: UInt32(fileIndex), persisted: UInt64(newPersisted)),
                    priority: .control
                )
            }
            lastAckBytes = newPersisted
            lastAckMono = nowMono
        }
        openWriters[transferId] = (fileIndex: fileIndex, writer: writer, lastAckBytes: lastAckBytes, lastAckMono: lastAckMono)

        await apply(
            transferId: transferId,
            event: .chunkWritten(index: fileIndex, persisted: newPersisted, localNow: clock.localNow(), nowWall: clock.wallMs())
        )
        updateProgress(transferId: transferId)
    }

    /// 对方违反传输协议（文件顺序错乱、offset 不连续）：按协议错误关闭连接（E3），相关任务随会话关闭转为已中断。
    private func closeForViolation(peer: DeviceId) async {
        if let session = await sessionManager.session(for: peer) {
            await session.connection.close(reason: .protocolError)
        }
    }

    private func handleResumeRequest(peer: DeviceId, transferId: TransferId) async {
        guard let session = await sessionManager.session(for: peer) else { return }
        guard let task = tasks[transferId], !task.state.isTerminal, task.direction == .receive else {
            // 已结束的任务：在内存中，或已移出内存 / 应用重启过时从 TaskStore 读出（R6），与 Android / Windows 一致
            var settled = tasks[transferId]
            if settled == nil {
                settled = await taskStore.get(transferId)
            }
            if let t = settled, t.peer == peer, t.state.isTerminal {
                await answerSettled(session: session, task: t)
                return
            }
            await session.connection.send(.transferCancel(transferId: transferId, reason: .unknownTransfer), priority: .control)
            return
        }
        if task.state == .interrupted {
            await apply(transferId: transferId, event: .resumeRequested)
        }
        let states = await buildResumeStates(for: task)
        await session.connection.send(.resumeState(transferId: transferId, files: states), priority: .control)
        startResumeStepTimer(transferId: transferId, ms: Self.resumeStepMs)
    }

    /// 已结束的任务被请求续传：本机作为接收方已完成（对方没收到最后的 FILE_RESULT）→ 回复全部已结束的 RESUME_STATE，
    /// 对方据此全部 SKIP 并完成；其他情况告知对方已取消。
    private func answerSettled(session: ActiveSession, task: TransferTask) async {
        if task.direction == .receive && task.state == .completed {
            let states = task.files.map { f in
                ResumeFileState(fileIndex: UInt32(f.index), state: f.state == .completed ? .completed : .terminal, persisted: 0)
            }
            await session.connection.send(.resumeState(transferId: task.transferId, files: states), priority: .control)
        } else {
            await session.connection.send(.transferCancel(transferId: task.transferId, reason: .user), priority: .control)
        }
    }

    private func handleResumeState(peer: DeviceId, transferId: TransferId, states: [ResumeFileState]) async {
        guard let session = await sessionManager.session(for: peer) else { return }
        guard let task = tasks[transferId], !task.state.isTerminal, task.direction == .send else {
            await session.connection.send(.transferCancel(transferId: transferId, reason: .unknownTransfer), priority: .control)
            return
        }
        if task.state == .interrupted {
            await apply(transferId: transferId, event: .resumeRequested)
        }
        var stats: [SourceStat?] = []
        stats.reserveCapacity(task.files.count)
        for f in task.files {
            if let ref = f.sourceRef, case .success(let meta) = await sourceFiles.stat(ref) {
                stats.append(SourceStat(size: meta.size, mtime: meta.mtime))
            } else {
                stats.append(nil)
            }
        }
        let plan = ResumePlanner.plan(task: task, state: states, stats: stats)
        await apply(transferId: transferId, event: .resumePlanned(plan))
    }

    private func buildResumeStates(for snapshot: TransferTask) async -> [ResumeFileState] {
        // 先等仍在进行的校验与提交结束，再读取文件列表：断开前已提交的文件按已完成上报，不会被重复接收（T5）
        if let pendingVerify = verifyTasks[snapshot.transferId] {
            await pendingVerify.value
        }
        let task = tasks[snapshot.transferId] ?? snapshot
        var result: [ResumeFileState] = []
        for f in task.files {
            let wireStatus: ResumeFileStatus
            let persisted: UInt64
            if f.state == .completed {
                wireStatus = .completed
                persisted = UInt64(f.size)
            } else if f.state.isTerminal {
                wireStatus = .terminal
                persisted = 0
            } else if let ref = f.tempRef, let tempLen = await receiveStorage.tempSize(ref), tempLen > 0 {
                wireStatus = .partial
                persisted = UInt64(tempLen)
            } else {
                wireStatus = .none
                persisted = 0
            }
            result.append(ResumeFileState(fileIndex: UInt32(f.index), state: wireStatus, persisted: persisted))
        }
        return result
    }

    // MARK: - Reducer & Effect Execution

    private func apply(transferId: TransferId, event: TransferEvent) async {
        guard let existing = tasks[transferId] else { return }
        let step = TransferReducer.reduce(existing, event)
        var updated = step.state
        updated.updatedAtUtcMs = clock.wallMs()
        tasks[transferId] = updated
        let structural = Self.isStructuralChange(existing, updated)

        if updated.state != .resuming {
            resumeTimers.removeValue(forKey: transferId)?.cancel()
        }
        if updated.state == .running && existing.state != .running {
            var calc = ProgressCalculator()
            calc.reset(nowMono: clock.monotonicMs(), transferred: totalTransferred(updated))
            progressCalculators[transferId] = calc
        }
        if updated.state.isTerminal {
            await closeWriter(for: transferId)
            await stopSendLoop(transferId, peer: updated.peer, dropQueued: true)
            offerTimers.removeValue(forKey: transferId)?.cancel()
            // verifyTasks 不在这里移除：校验任务自己结束时移除（SC3），之前不会被移出内存（evictSettledTasks）
            progressSnapshots.removeValue(forKey: transferId)
            progressCalculators.removeValue(forKey: transferId)
        }

        await persist(updated, force: false)

        for fx in step.effects {
            await execute(transferId: transferId, task: updated, effect: fx)
        }
        if updated.state.isTerminal && !existing.state.isTerminal {
            evictSettledTasks()
        }
        await syncActiveTransferLifecycle()
        if structural {
            await onRecordsChanged?()
            await onTasksChanged?()
        } else {
            schedulePublish()
        }
    }

    private func execute(transferId: TransferId, task: TransferTask, effect: TransferEffect) async {
        switch effect {
        case .send(let msg):
            if let session = await sessionManager.session(for: task.peer) {
                await session.connection.send(msg, priority: .control)
            }
        case .startFile(let index, let offset):
            await stopSendLoop(transferId, peer: task.peer, dropQueued: false)
            sendLoops[transferId] = Task { [weak self] in
                await self?.streamFile(transferId: transferId, fileIndex: index, offset: offset)
            }
        case .stopSending:
            await stopSendLoop(transferId, peer: task.peer, dropQueued: true)
        case .verify(let index, let expectedSha256):
            let seq = nextVerifySeq
            nextVerifySeq += 1
            verifySeqs[transferId] = seq
            verifyTasks[transferId] = Task { [weak self] in
                await self?.verifyAndCommit(transferId: transferId, fileIndex: index, expectedSha256: expectedSha256)
                await self?.verifyFinished(transferId: transferId, seq: seq)
            }
        case .deleteTemp(let index):
            if let f = task.files.first(where: { $0.index == index }), let ref = f.tempRef {
                await receiveStorage.deleteTemp(ref)
            }
        case .addPendingCancel:
            _ = await taskStore.addPendingCancel(peer: task.peer, transferId: transferId)
        case .startOfferTimer(let ms):
            startOfferTimer(transferId: transferId, ms: ms)
        case .cancelOfferTimer:
            offerTimers.removeValue(forKey: transferId)?.cancel()
        case .startResume, .abortResume:
            break
        case .protocolViolation:
            // 与 Android/Windows 一致：按协议错误关闭连接，同一会话上的其他任务也以 PROTOCOL_ERROR 中断
            await closeForViolation(peer: task.peer)
        }
    }

    /// 停止发送循环：取消读盘任务并唤醒窗口等待；dropQueued 时同时丢弃连接写队列里该任务尚未写出的数据块。
    private func stopSendLoop(_ transferId: TransferId, peer: DeviceId, dropQueued: Bool) async {
        let loop = sendLoops.removeValue(forKey: transferId)
        loop?.cancel()
        windowWaiters.removeValue(forKey: transferId)?.resume()
        if dropQueued, loop != nil, let session = await sessionManager.session(for: peer) {
            await session.connection.dropQueuedChunks(transferId: transferId)
        }
    }

    /// 发送方当前文件的未确认数据是否已达到 4 MiB 窗口（C1.13）；已确认位置来自 FILE_ACK（files[].persisted）。
    private func windowFull(transferId: TransferId, fileIndex: Int, cursor: Int64) -> Bool {
        guard let task = tasks[transferId], task.state == .running,
              let file = task.files.first(where: { $0.index == fileIndex }) else {
            return false
        }
        return cursor + Int64(ProtocolConstants.maxChunk) - file.persisted > Self.windowBytes
    }

    private func streamFile(transferId: TransferId, fileIndex: Int, offset: Int64) async {
        guard let task = tasks[transferId],
              let file = task.files.first(where: { $0.index == fileIndex }),
              let sourceRef = file.sourceRef,
              let session = await sessionManager.session(for: task.peer) else {
            await apply(transferId: transferId, event: .sourceReadFailed(index: fileIndex))
            return
        }

        var hasher = SHA256()
        // 续传时先对前缀 [0, offset) 计算增量 SHA-256
        if offset > 0 {
            guard case .success(let prefixReader) = await sourceFiles.openForRead(sourceRef, offset: 0) else {
                await apply(transferId: transferId, event: .sourceReadFailed(index: fileIndex))
                return
            }
            var remaining = offset
            while remaining > 0 && !Task.isCancelled {
                let toRead = Int(min(Int64(ProtocolConstants.maxChunk), remaining))
                switch await prefixReader.read(maxBytes: toRead) {
                case .success(let chunk?):
                    hasher.update(data: chunk)
                    remaining -= Int64(chunk.count)
                case .success(nil), .failure:
                    await prefixReader.close()
                    await apply(transferId: transferId, event: .sourceReadFailed(index: fileIndex))
                    return
                }
            }
            await prefixReader.close()
        }

        guard case .success(let reader) = await sourceFiles.openForRead(sourceRef, offset: offset) else {
            await apply(transferId: transferId, event: .sourceReadFailed(index: fileIndex))
            return
        }
        defer { Task { await reader.close() } }

        var cursor = offset
        while !Task.isCancelled {
            // 未确认数据不超过 4 MiB（C1.13）：窗口已满时等待对方 FILE_ACK
            while !Task.isCancelled && windowFull(transferId: transferId, fileIndex: fileIndex, cursor: cursor) {
                await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
                    windowWaiters.updateValue(cont, forKey: transferId)?.resume()
                }
            }
            if Task.isCancelled {
                return
            }
            switch await reader.read(maxBytes: ProtocolConstants.maxChunk) {
            case .failure:
                await apply(transferId: transferId, event: .sourceReadFailed(index: fileIndex))
                return
            case .success(nil):
                let digest = Data(hasher.finalize())
                await session.connection.send(
                    .fileEnd(transferId: transferId, fileIndex: UInt32(fileIndex), sha256: digest),
                    priority: .fileChunk
                )
                await apply(transferId: transferId, event: .fileEndSent(index: fileIndex, sha256: digest))
                return
            case .success(let chunk?):
                if chunk.isEmpty { continue }
                hasher.update(data: chunk)
                await session.connection.send(
                    .fileChunk(transferId: transferId, fileIndex: UInt32(fileIndex), offset: UInt64(cursor), data: chunk),
                    priority: .fileChunk
                )
                cursor += Int64(chunk.count)
                await Task.yield()
            }
        }
    }

    private func verifyAndCommit(transferId: TransferId, fileIndex: Int, expectedSha256: Data) async {
        guard let task = tasks[transferId],
              let file = task.files.first(where: { $0.index == fileIndex }) else {
            return
        }
        let dir = task.receiveDir ?? .default
        let tempRef: TempRef
        if let ref = file.tempRef {
            tempRef = ref
        } else {
            // 0 字节文件尚未收到任何 chunk，直接创建空临时文件
            tempRef = await receiveStorage.createTemp(dir: dir, task: transferId, index: fileIndex)
            if case .success(let w) = await receiveStorage.openTempForWrite(tempRef, offset: 0) {
                _ = await w.flushSync()
                await w.close()
            }
        }

        guard case .success(let reader) = await receiveStorage.openTempForRead(tempRef) else {
            await finishVerify(transferId: transferId, fileIndex: fileIndex, outcome: .commitFailed(detail: "无法读取临时文件"))
            return
        }

        var hasher = SHA256()
        var actualSize: Int64 = 0
        while true {
            switch await reader.read(maxBytes: ProtocolConstants.maxChunk) {
            case .failure(let err):
                await reader.close()
                await finishVerify(transferId: transferId, fileIndex: fileIndex, outcome: .commitFailed(detail: err.detail))
                return
            case .success(nil):
                break
            case .success(let chunk?):
                hasher.update(data: chunk)
                actualSize += Int64(chunk.count)
                continue
            }
            break
        }
        await reader.close()

        let actualHash = Data(hasher.finalize())
        guard actualSize == file.size && actualHash == expectedSha256 else {
            await finishVerify(transferId: transferId, fileIndex: fileIndex, outcome: .checksumMismatch)
            return
        }

        let started = file.startedAt ?? clock.localNow()
        let sanitized = FileNameSanitizer.sanitize(file.originalName, profile: receiveStorage.fsProfile, now: started)
        let finalName = await resolveCollision(name: sanitized, dir: dir)

        switch await receiveStorage.commitTemp(tempRef, dir: dir, finalName: finalName, mtime: file.mtime) {
        case .failed(let detail):
            await finishVerify(transferId: transferId, fileIndex: fileIndex, outcome: .commitFailed(detail: detail))
        case .ok(let committedName, let fullPath, let storedRef):
            await finishVerify(
                transferId: transferId,
                fileIndex: fileIndex,
                outcome: .committed(finalName: committedName, fullPath: fullPath, storedRef: storedRef)
            )
            // 校验期间任务已被移出（删除会话）：不再发通知
            let stillKnown = tasks[transferId] != nil
            if stillKnown, await lifecycle.isInBackground() {
                await notifier.notifyFileCompleted(
                    key: .file(transferId: transferId, index: fileIndex),
                    peerName: task.peerName,
                    fileName: committedName,
                    file: storedRef
                )
                rememberNotified(peer: task.peer, key: .file(transferId: transferId, index: fileIndex))
            }
        }
    }

    /// 把校验 / 提交结果交给归约器。任务已不在 RUNNING（期间断开、开始续传或被取消）而文件已经以最终名称保存时，
    /// 直接把该文件记为已完成（否则续传会重复接收同一文件，T5）；文件在当前状态下已是终态时不再改动。
    private func finishVerify(transferId: TransferId, fileIndex: Int, outcome: VerifyOutcome) async {
        guard let task = tasks[transferId] else { return }
        if task.state == .running {
            await apply(transferId: transferId, event: .verifyDone(index: fileIndex, outcome: outcome))
            return
        }
        guard case .committed(let finalName, let fullPath, let storedRef) = outcome,
              let pos = task.files.firstIndex(where: { $0.index == fileIndex }),
              !task.files[pos].state.isTerminal else {
            return
        }
        var updated = task
        updated.files[pos].state = .completed
        updated.files[pos].persisted = updated.files[pos].size
        updated.files[pos].finalName = finalName
        updated.files[pos].fullPath = fullPath
        updated.files[pos].storedRef = storedRef
        updated.updatedAtUtcMs = clock.wallMs()
        tasks[transferId] = updated
        await persist(updated, force: true)
        await onRecordsChanged?()
        await onTasksChanged?()
    }

    /// 校验任务结束（SC3）：移除它登记的 verifyTasks 条目；任务此时已结束时补做移出内存的检查。
    private func verifyFinished(transferId: TransferId, seq: Int64) {
        guard verifySeqs[transferId] == seq else { return }
        verifySeqs.removeValue(forKey: transferId)
        verifyTasks.removeValue(forKey: transferId)
        if let t = tasks[transferId], t.state.isTerminal {
            evictSettledTasks()
        }
    }

    /// 记下发给 peer 的任务 / 文件通知（R7）；每个对端只保留最近 notifiedKeysPerPeer 个。
    private func rememberNotified(peer: DeviceId, key: NotifyKey) {
        var keys = notifiedKeys[peer] ?? []
        keys.removeAll { $0 == key }
        keys.append(key)
        if keys.count > Self.notifiedKeysPerPeer {
            keys.removeFirst(keys.count - Self.notifiedKeysPerPeer)
        }
        notifiedKeys[peer] = keys
    }

    private func resolveCollision(name: String, dir: DirRef) async -> String {
        if !(await receiveStorage.exists(dir, name: name)) {
            return name
        }
        let profile = receiveStorage.fsProfile
        var n = 1
        while true {
            let probeName = NameCollisionResolver.resolve(name, profile: profile, startAt: n) { $0 == name }
            if !(await receiveStorage.exists(dir, name: probeName)) {
                return probeName
            }
            n += 1
        }
    }

    private func startOfferTimer(transferId: TransferId, ms: Int64) {
        offerTimers[transferId]?.cancel()
        offerTimers[transferId] = Task { [weak self] in
            do {
                try await self?.clock.sleep(milliseconds: ms)
                await self?.handleOfferTimeout(transferId: transferId)
            } catch {}
        }
    }

    private func handleOfferTimeout(transferId: TransferId) async {
        incomingOfferQueue.removeAll { $0.transferId == transferId }
        await apply(transferId: transferId, event: .offerTimedOut)
    }

    /// 续传时等待对方的下一条续传消息；到时仍处于 RESUMING 则回到“已中断”（与 Android / Windows 的 resumeStepMs 一致）。
    private func startResumeStepTimer(transferId: TransferId, ms: Int64) {
        resumeTimers[transferId]?.cancel()
        resumeTimers[transferId] = Task { [weak self] in
            do {
                try await self?.clock.sleep(milliseconds: ms)
                await self?.handleResumeStepTimeout(transferId: transferId)
            } catch {}
        }
    }

    private func handleResumeStepTimeout(transferId: TransferId) async {
        resumeTimers.removeValue(forKey: transferId)
        guard tasks[transferId]?.state == .resuming else { return }
        await apply(transferId: transferId, event: .resumeFailed(reason: .peerUnresponsive))
    }

    /// 发送方等待 RESUME_STATE 的时限：接收方可能先要重算未完成文件的临时文件哈希（长度最多为已确认字节数加一个窗口）。
    private func stateWaitMs(_ task: TransferTask) -> Int64 {
        var bytes: Int64 = 0
        for f in task.files where !f.state.isTerminal {
            bytes += min(f.size, f.persisted + Self.windowBytes)
        }
        return Self.resumeStepMs + bytes / Self.prefixHashBytesPerSec * 1000
    }

    /// T6：内存中只保留全部未结束的任务和最近结束的 settledKept 个任务；更早结束的移出内存（记录仍在存储中）。
    /// 仍有校验或提交在进行的任务不移出，避免丢失迟到的提交结果。
    private func evictSettledTasks() {
        let settled = tasks.values.filter { $0.state.isTerminal && verifyTasks[$0.transferId] == nil }
        guard settled.count > Self.settledKept else { return }
        let oldest = settled.sorted { $0.updatedAtUtcMs < $1.updatedAtUtcMs }.prefix(settled.count - Self.settledKept)
        for t in oldest {
            let tid = t.transferId
            tasks.removeValue(forKey: tid)
            lastSaved.removeValue(forKey: tid)
            lastSavedAtMono.removeValue(forKey: tid)
            progressSnapshots.removeValue(forKey: tid)
            progressCalculators.removeValue(forKey: tid)
            resumeTimers.removeValue(forKey: tid)?.cancel()
        }
    }

    private func closeWriter(for transferId: TransferId) async {
        if let open = openWriters.removeValue(forKey: transferId) {
            _ = await open.writer.flushSync()
            await open.writer.close()
        }
    }

    // MARK: - Persistence & Publishing

    /// 写库（M2）：状态、中断原因或任何文件的状态 / 临时文件引用 / 大小变化时立即写入；只有进度变化时最多每 1 s 写一次。
    private func persist(_ task: TransferTask, force: Bool) async {
        let tid = task.transferId
        let now = clock.monotonicMs()
        let previous = lastSaved[tid]
        if !force {
            if let previous {
                if previous == task {
                    return
                }
                if !Self.isStructuralChange(previous, task), let at = lastSavedAtMono[tid], now - at < Self.saveIntervalMs {
                    return
                }
            }
        }
        lastSaved[tid] = task
        lastSavedAtMono[tid] = now
        if case .failed(let detail) = await taskStore.save(task) {
            await onNotice?(.storeFailed(detail: detail))
        }
    }

    private static func isStructuralChange(_ a: TransferTask, _ b: TransferTask) -> Bool {
        if a.state != b.state || a.interrupt != b.interrupt || a.receiveDir != b.receiveDir || a.files.count != b.files.count {
            return true
        }
        for i in 0..<a.files.count {
            let fa = a.files[i]
            let fb = b.files[i]
            if fa.state != fb.state || fa.tempRef != fb.tempRef || fa.size != fb.size {
                return true
            }
        }
        return false
    }

    /// 只有进度变化时合并发布：250 ms 内最多发布一次快照。
    private func schedulePublish() {
        guard !publishScheduled else { return }
        publishScheduled = true
        Task { [weak self] in
            do {
                try await self?.clock.sleep(milliseconds: FileTransferEngine.publishIntervalMs)
            } catch {}
            await self?.flushScheduledPublish()
        }
    }

    private func flushScheduledPublish() async {
        publishScheduled = false
        await onTasksChanged?()
    }

    private func totalTransferred(_ task: TransferTask) -> Int64 {
        task.files.reduce(Int64(0)) { acc, f in
            acc + (f.state == .completed ? f.size : f.persisted)
        }
    }

    private func totalSize(_ task: TransferTask) -> Int64 {
        task.files.reduce(Int64(0)) { $0 + $1.size }
    }

    private func updateProgress(transferId: TransferId) {
        guard let task = tasks[transferId], task.state == .running else { return }
        let now = clock.monotonicMs()
        let transferred = totalTransferred(task)
        var calc = progressCalculators[transferId] ?? ProgressCalculator()
        calc.sample(nowMono: now, transferred: transferred)
        progressCalculators[transferId] = calc
        progressSnapshots[transferId] = calc.snapshot(nowMono: now, total: totalSize(task), completed: task.state == .completed)
    }

    /// 只在“有进行中的传输”发生变化时通知系统服务（避免每个数据块都切换到主线程）。
    private func syncActiveTransferLifecycle() async {
        let hasActive = tasks.values.contains { $0.state.isActive }
        guard reportedTransferActive != hasActive else { return }
        reportedTransferActive = hasActive
        await lifecycle.setTransferActive(hasActive)
    }
}
