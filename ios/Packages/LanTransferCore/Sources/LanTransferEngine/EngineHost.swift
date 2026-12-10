import Foundation
import LanTransferDomain
import LanTransferProtocol

/// 引擎对外聚合快照，驱动 SwiftUI 主界面状态更新。
public struct EngineSnapshot: Sendable {
    public let identityLoad: IdentityLoad?
    public let localInterfaces: [LocalInterface]
    public let listenPort: Int?
    public let listenFailed: Bool
    public let discoveryStatus: DiscoveryStatus
    public let discoveredDevices: [DeviceEntry]
    public let trustedDevices: [TrustedDevice]
    public let connectedPeers: Set<DeviceId>
    public let pairingState: PairingUiState
    public let pendingOffers: [PendingIncomingOffer]
    public let tasks: [TransferTask]
    public let progress: [TransferId: TransferProgress]
    public let history: [HistoryRecord]
    public let settings: Settings
    public let notificationsEnabled: Bool

    public init(
        identityLoad: IdentityLoad?,
        localInterfaces: [LocalInterface],
        listenPort: Int?,
        listenFailed: Bool,
        discoveryStatus: DiscoveryStatus,
        discoveredDevices: [DeviceEntry],
        trustedDevices: [TrustedDevice],
        connectedPeers: Set<DeviceId>,
        pairingState: PairingUiState,
        pendingOffers: [PendingIncomingOffer],
        tasks: [TransferTask],
        progress: [TransferId: TransferProgress],
        history: [HistoryRecord],
        settings: Settings,
        notificationsEnabled: Bool
    ) {
        self.identityLoad = identityLoad
        self.localInterfaces = localInterfaces
        self.listenPort = listenPort
        self.listenFailed = listenFailed
        self.discoveryStatus = discoveryStatus
        self.discoveredDevices = discoveredDevices
        self.trustedDevices = trustedDevices
        self.connectedPeers = connectedPeers
        self.pairingState = pairingState
        self.pendingOffers = pendingOffers
        self.tasks = tasks
        self.progress = progress
        self.history = history
        self.settings = settings
        self.notificationsEnabled = notificationsEnabled
    }
}

/// 引擎统一门面（actor）：协调身份加载、网络监控、发现、配对、无损文字与文件传输五大服务。
public actor EngineHost {
    /// 监听意外失效后重新监听的退避间隔：1 s、2 s、5 s，之后每 30 s。
    private static let listenRetryDelaysMs: [Int64] = [1_000, 2_000, 5_000, 30_000]

    public let sessionManager: SessionManager
    public let discoveryService: DiscoveryService
    public let pairingService: PairingService
    public let textService: TextService
    public let fileTransferEngine: FileTransferEngine

    private let networkMonitor: any NetworkMonitor
    private let identityStore: any IdentityStore
    private let trustStore: any TrustStore
    private let historyStore: any HistoryStore
    private let taskStore: any TaskStore
    private let settingsStore: any SettingsStore
    private let receiveStorage: any ReceiveStorage
    private let notifier: any Notifier
    private let clock: any ClockPort

    private var identityLoad: IdentityLoad?
    private var listenFailed: Bool = false
    private var networkingRunning: Bool = false
    /// 调用过 startNetworking 且之后没有 stopNetworking：监听意外失效时据此自动重新监听。
    private var wantsNetworking: Bool = false
    private var listenRetryTask: Task<Void, Never>?
    private var listenRetryAttempt: Int = 0
    /// 历史记录缓存：只在文字、任务状态或删除操作改变记录后重新读取，进度刷新不再每次读取 10k 条记录。
    /// historyVersion 在记录变化时加 1；historyCacheVersion 是缓存内容对应的版本。
    private var historyCache: [HistoryRecord] = []
    private var historyVersion: Int64 = 1
    private var historyCacheVersion: Int64 = 0
    private var monitorTask: Task<Void, Never>?
    private var snapshotObservers: [UUID: AsyncStream<EngineSnapshot>.Continuation] = [:]
    private var noticeObservers: [UUID: AsyncStream<EngineNotice>.Continuation] = [:]

    public init(
        networkMonitor: any NetworkMonitor,
        transport: any Transport,
        receiveStorage: any ReceiveStorage,
        sourceFiles: any SourceFiles,
        identityStore: any IdentityStore,
        trustStore: any TrustStore,
        historyStore: any HistoryStore,
        taskStore: any TaskStore,
        settingsStore: any SettingsStore,
        clipboard: any ClipboardPort,
        notifier: any Notifier,
        lifecycle: any AppLifecycle,
        clock: any ClockPort = SystemClock(),
        rng: any RngPort = SystemRng(),
        ephemeral: any EphemeralKeySource = EphemeralKeySources.secure,
        deviceType: DeviceType = .ios
    ) {
        self.networkMonitor = networkMonitor
        self.identityStore = identityStore
        self.trustStore = trustStore
        self.historyStore = historyStore
        self.taskStore = taskStore
        self.settingsStore = settingsStore
        self.receiveStorage = receiveStorage
        self.notifier = notifier
        self.clock = clock

        let guardActor = LocalNetworkGuard(transport: transport, networkMonitor: networkMonitor)
        self.sessionManager = SessionManager(
            transport: transport,
            networkGuard: guardActor,
            networkMonitor: networkMonitor,
            trustStore: trustStore,
            clock: clock,
            ephemeral: ephemeral,
            deviceType: deviceType
        )
        self.discoveryService = DiscoveryService(
            transport: transport,
            networkMonitor: networkMonitor,
            clock: clock,
            deviceType: deviceType
        )
        self.pairingService = PairingService(
            sessionManager: sessionManager,
            trustStore: trustStore,
            notifier: notifier,
            lifecycle: lifecycle,
            clock: clock,
            rng: rng
        )
        self.textService = TextService(
            sessionManager: sessionManager,
            historyStore: historyStore,
            trustStore: trustStore,
            settingsStore: settingsStore,
            clipboard: clipboard,
            notifier: notifier,
            lifecycle: lifecycle,
            clock: clock,
            rng: rng
        )
        self.fileTransferEngine = FileTransferEngine(
            sessionManager: sessionManager,
            receiveStorage: receiveStorage,
            sourceFiles: sourceFiles,
            taskStore: taskStore,
            trustStore: trustStore,
            settingsStore: settingsStore,
            notifier: notifier,
            lifecycle: lifecycle,
            clock: clock,
            rng: rng
        )
    }

    public func observeSnapshots() -> AsyncStream<EngineSnapshot> {
        let id = UUID()
        let (stream, continuation) = AsyncStream<EngineSnapshot>.makeStream()
        snapshotObservers[id] = continuation
        continuation.onTermination = { [weak self] _ in
            guard let host = self else { return }
            Task { await host.removeSnapshotObserver(id) }
        }
        Task {
            let snap = await self.snapshot()
            continuation.yield(snap)
        }
        return stream
    }

    public func observeNotices() -> AsyncStream<EngineNotice> {
        let id = UUID()
        let (stream, continuation) = AsyncStream<EngineNotice>.makeStream()
        noticeObservers[id] = continuation
        continuation.onTermination = { [weak self] _ in
            guard let host = self else { return }
            Task { await host.removeNoticeObserver(id) }
        }
        return stream
    }

    /// 启动引擎：加载本机身份、恢复历史与未完成任务、并启动局域网监听与自动发现。
    public func start() async {
        let loaded = await identityStore.loadOrCreate()
        self.identityLoad = loaded
        guard let identity = loaded.readyIdentity else {
            await publishSnapshot()
            return
        }

        let trusted = await trustStore.all()
        await discoveryService.configure(
            selfId: identity.deviceId,
            displayName: identity.displayName,
            trustedIds: Set(trusted.map(\.deviceId))
        ) { [weak self] _, _ in
            await self?.publishSnapshot()
        }

        await sessionManager.configure(
            identity: identity,
            addressLookup: { [discoveryService] peerId in
                await discoveryService.addressOf(peerId)
            },
            onSessionOpened: { [weak self] session in
                await self?.fileTransferEngine.handleSessionOpened(session)
                await self?.publishSnapshot()
            },
            onSessionClosed: { [weak self] peerId, reason in
                await self?.fileTransferEngine.handleSessionClosed(peer: peerId, reason: reason)
                await self?.publishSnapshot()
            },
            onInboundMessage: { [weak self] peerId, msg in
                await self?.routeInbound(peer: peerId, message: msg)
            },
            onInboundPairing: { [weak self] pending in
                await self?.pairingService.handleInboundPairing(pending)
            },
            onInboundFailure: { [weak self] failure in
                await self?.publishNotice(.inboundFailure(failure))
            },
            onListenerEnded: { [weak self] in
                await self?.handleListenerEnded()
            }
        )

        await pairingService.configure(
            identity: identity,
            onStateChange: { [weak self] _ in
                await self?.publishSnapshot()
            },
            onNotice: { [weak self] notice in
                await self?.publishNotice(notice)
            },
            onTrustChanged: { [weak self] in
                await self?.syncTrustedToDiscovery()
                await self?.publishSnapshot()
            },
            onUnpairedPeer: { [weak self] peer in
                await self?.fileTransferEngine.cancelAllForPeer(peer, reason: .unpaired)
            }
        )

        await textService.configure(
            onHistoryChanged: { [weak self] in
                await self?.historyChanged()
            },
            onNotice: { [weak self] notice in
                await self?.publishNotice(notice)
            }
        )

        await fileTransferEngine.configure(
            onTasksChanged: { [weak self] in
                await self?.publishSnapshot()
            },
            onNotice: { [weak self] notice in
                await self?.publishNotice(notice)
            },
            onRecordsChanged: { [weak self] in
                await self?.markHistoryDirty()
            }
        )

        await textService.restoreFromHistory()
        await fileTransferEngine.restoreAndCleanup()
        await startNetworking()

        monitorTask?.cancel()
        monitorTask = Task { [weak self] in
            guard let self else { return }
            for await interfaces in self.networkMonitor.interfacesStream {
                await self.handleInterfacesChanged(interfaces)
            }
        }
    }

    /// 启动局域网监听与自动发现。已在运行且监听仍有效时只刷新快照；监听已失效（或从未成功）时重新启动。
    public func startNetworking() async {
        guard identityLoad?.readyIdentity != nil else { return }
        wantsNetworking = true
        let currentPort = await sessionManager.listeningPort
        if networkingRunning, currentPort != nil {
            await publishSnapshot()
            return
        }
        cancelListenRetry()
        listenRetryAttempt = 0
        let ok = await bringUpNetworking()
        if !ok, wantsNetworking {
            // 启动时监听失败（例如端口暂时被占用）：与监听意外失效相同，按 1/2/5/30 s 退避重试（SC4）
            scheduleListenRetry()
        }
        await publishSnapshot()
    }

    public func stopNetworking(reason: SessionCloseReason) async {
        wantsNetworking = false
        cancelListenRetry()
        networkingRunning = false
        await discoveryService.stop()
        await sessionManager.stopAll(reason: reason)
        await publishSnapshot()
    }

    /// 重新启动网络：正在运行时先停止（关闭全部 Session），再启动；传输层失效之后同样可用。
    public func restartNetworking() async {
        guard identityLoad?.readyIdentity != nil else { return }
        if networkingRunning {
            await stopNetworking(reason: .normal)
        }
        await startNetworking()
    }

    /// 开始监听并启动发现；监听失败时如实报告（listenFailed、发现停止）。返回是否成功。
    private func bringUpNetworking() async -> Bool {
        if let port = await sessionManager.startListening() {
            listenFailed = false
            networkingRunning = true
            listenRetryAttempt = 0
            await discoveryService.start(listenPort: port)
            return true
        }
        listenFailed = true
        networkingRunning = false
        await discoveryService.stop()
        return false
    }

    /// 监听在未调用 stopNetworking 的情况下失效（accept 返回 nil）：停止发现、如实报告，并按退避重新监听。
    private func handleListenerEnded() async {
        guard networkingRunning || wantsNetworking else { return }
        networkingRunning = false
        listenFailed = true
        await discoveryService.stop()
        await publishSnapshot()
        if wantsNetworking {
            scheduleListenRetry()
        }
    }

    private func scheduleListenRetry() {
        listenRetryTask?.cancel()
        let delays = EngineHost.listenRetryDelaysMs
        let delay = delays[min(listenRetryAttempt, delays.count - 1)]
        listenRetryAttempt += 1
        listenRetryTask = Task { [weak self] in
            do {
                try await self?.clock.sleep(milliseconds: delay)
                await self?.retryListening()
            } catch {}
        }
    }

    private func cancelListenRetry() {
        listenRetryTask?.cancel()
        listenRetryTask = nil
    }

    private func retryListening() async {
        listenRetryTask = nil
        guard wantsNetworking, !networkingRunning, identityLoad?.readyIdentity != nil else { return }
        let ok = await bringUpNetworking()
        if !ok, wantsNetworking {
            scheduleListenRetry()
        }
        await publishSnapshot()
    }

    public func updateDisplayName(_ input: String) async -> NameCheck {
        let check = DisplayNameRules.validateUserInput(input)
        guard case .ok(let cleaned, _) = check else {
            return check
        }
        let res = await identityStore.setDisplayName(cleaned)
        if case .failed(let detail) = res {
            await publishNotice(.storeFailed(detail: detail))
            return check
        }
        await sessionManager.updateLocalDisplayName(cleaned)
        await discoveryService.updateDisplayName(cleaned)
        await pairingService.updateLocalDisplayName(cleaned)
        if let cur = identityLoad?.readyIdentity {
            var updated = cur
            updated.displayName = cleaned
            identityLoad = .loaded(updated)
        }
        await publishSnapshot()
        return check
    }

    public func setAutoAccept(peer: DeviceId, enabled: Bool) async {
        if case .failed(let detail) = await trustStore.setAutoAccept(peer, enabled: enabled) {
            await publishNotice(.storeFailed(detail: detail))
        }
        await publishSnapshot()
    }

    public func updateSettings(_ transform: @escaping @Sendable (Settings) -> Settings) async {
        if case .failed(let detail) = await settingsStore.update(transform) {
            await publishNotice(.storeFailed(detail: detail))
        }
        await publishSnapshot()
    }

    public func deleteTextRecord(_ record: TextRecord) async {
        await textService.forget(keys: [TextKey(peer: record.peer, messageId: record.messageId)])
        if case .failed(let detail) = await historyStore.delete(RecordId(record.seq)) {
            await publishNotice(.storeFailed(detail: detail))
        }
        markHistoryDirty()
        await publishSnapshot()
    }

    public func deleteFileRecord(_ record: FileRecord, deleteLocalFile: Bool) async -> Bool {
        if deleteLocalFile, let storedRef = record.file.storedRef {
            let ok = await receiveStorage.deleteStoredFile(storedRef)
            if !ok {
                return false
            }
        }
        if !record.taskState.isTerminal {
            await fileTransferEngine.cancelTask(transferId: record.file.transferId)
        }
        if case .failed(let detail) = await historyStore.deleteFileRecord(transferId: record.file.transferId, index: record.file.index) {
            await publishNotice(.storeFailed(detail: detail))
        }
        markHistoryDirty()
        await publishSnapshot()
        return true
    }

    public func clearAllHistory() async {
        let unfinished = await fileTransferEngine.allTasks().filter { !$0.state.isTerminal }
        for t in unfinished {
            await fileTransferEngine.cancelTask(transferId: t.transferId)
        }
        if case .failed(let detail) = await historyStore.clearAll() {
            await publishNotice(.storeFailed(detail: detail))
        }
        markHistoryDirty()
        await publishSnapshot()
    }

    /// 删除与可信设备的会话（D8）：解除配对（删除信任、取消进行中的任务、关闭 Session），把该对端的任务移出内存，
    /// 丢弃文字服务中该对端的状态，再删除 History_Store 中该对端的全部文字、任务、文件与待送达取消记录。已保存的接收文件保留。
    /// 返回是否全部成功（R3）。信任未能删除时对方仍可自动重连：发出 storeFailed 后中止，不删除记录（与 Android / Windows 一致）。
    @discardableResult
    public func deleteConversation(peer: DeviceId) async -> Bool {
        if case .failed(let detail) = await pairingService.unpair(peer: peer) {
            await publishNotice(.storeFailed(detail: detail))
            await publishSnapshot()
            return false
        }
        await fileTransferEngine.forgetPeer(peer)
        await textService.forgetPeer(peer)
        var ok = true
        if case .failed(let detail) = await historyStore.deletePeerRecords(peer: peer) {
            await publishNotice(.storeFailed(detail: detail))
            ok = false
        }
        markHistoryDirty()
        await publishSnapshot()
        return ok
    }

    /// TaskStore 中与该对端最近的 limit 个任务（含已结束的，按记录时间升序），供会话界面显示不在引擎内存中的文件任务（D6）。
    public func storedTasks(peer: DeviceId, limit: Int) async -> [TransferTask] {
        await taskStore.recentForPeer(peer: peer, limit: limit)
    }

    public func currentQrText(forceRefresh: Bool = false) async -> String? {
        let interfaces = await networkMonitor.currentInterfaces()
        let port = await sessionManager.listeningPort
        return await pairingService.currentQrPayloadText(interfaces: interfaces, listenPort: port, forceRefresh: forceRefresh)
    }

    public func snapshot() async -> EngineSnapshot {
        let interfaces = await networkMonitor.currentInterfaces()
        let listenPort = await sessionManager.listeningPort
        let discoveryStatus = await discoveryService.currentStatus()
        let discovered = await discoveryService.currentDevices()
        let trusted = await trustStore.all()
        let connected = await sessionManager.connectedPeerIds()
        let pairingState = await pairingService.uiState()
        let offers = await fileTransferEngine.currentIncomingOffers()
        let tasks = await fileTransferEngine.allTasks()
        let progress = await fileTransferEngine.currentProgress()
        let history = await currentHistory()
        let settings = await settingsStore.current()
        let notifEnabled = await notifier.isEnabled()

        return EngineSnapshot(
            identityLoad: identityLoad,
            localInterfaces: interfaces,
            listenPort: listenPort,
            listenFailed: listenFailed,
            discoveryStatus: discoveryStatus,
            discoveredDevices: discovered,
            trustedDevices: trusted,
            connectedPeers: connected,
            pairingState: pairingState,
            pendingOffers: offers,
            tasks: tasks,
            progress: progress,
            history: history,
            settings: settings,
            notificationsEnabled: notifEnabled
        )
    }

    /// 历史记录：记录变化后才重新读取；读取失败时为空，下次快照再读。
    private func currentHistory() async -> [HistoryRecord] {
        let wanted = historyVersion
        if historyCacheVersion == wanted {
            return historyCache
        }
        switch await historyStore.list(limit: 10_000) {
        case .success(let items):
            // 并发的快照可能先后读取：只用不旧于缓存版本的结果更新缓存
            if wanted >= historyCacheVersion {
                historyCache = items
                historyCacheVersion = wanted
            }
            return historyCache
        case .failure:
            return []
        }
    }

    private func markHistoryDirty() {
        historyVersion += 1
    }

    private func historyChanged() async {
        markHistoryDirty()
        await publishSnapshot()
    }

    // MARK: - Internal Routing

    private func routeInbound(peer: DeviceId, message: ProtocolMessage) async {
        switch message.type {
        case .text, .textAck, .textCorrupt:
            await textService.handleInbound(peer: peer, message: message)
        case .fileOffer, .fileOfferReply, .fileChunk, .fileEnd, .fileAck, .fileResult, .fileReadFailed,
             .transferCancel, .resumeRequest, .resumeState, .resumePlan:
            await fileTransferEngine.handleInbound(peer: peer, message: message)
        default:
            break
        }
    }

    private func handleInterfacesChanged(_ interfaces: [LocalInterface]) async {
        await discoveryService.updateInterfaces(interfaces)
        // 监听失效后网络恢复：不必等退避计时，立即重试
        if wantsNetworking, !networkingRunning, listenRetryTask != nil, !interfaces.isEmpty {
            cancelListenRetry()
            await retryListening()
        }
        if networkingRunning, let port = await sessionManager.listeningPort {
            if !interfaces.isEmpty {
                let currentStatus = await discoveryService.currentStatus()
                if currentStatus == .stopped {
                    await discoveryService.start(listenPort: port)
                }
            } else {
                await discoveryService.stop()
            }
        }
        await publishSnapshot()
    }

    private func syncTrustedToDiscovery() async {
        let trusted = await trustStore.all()
        await discoveryService.updateTrusted(Set(trusted.map(\.deviceId)))
    }

    private func publishSnapshot() async {
        let snap = await snapshot()
        for cont in snapshotObservers.values {
            cont.yield(snap)
        }
    }

    private func publishNotice(_ notice: EngineNotice) async {
        for cont in noticeObservers.values {
            cont.yield(notice)
        }
    }

    private func removeSnapshotObserver(_ id: UUID) {
        snapshotObservers.removeValue(forKey: id)
    }

    private func removeNoticeObserver(_ id: UUID) {
        noticeObservers.removeValue(forKey: id)
    }
}
