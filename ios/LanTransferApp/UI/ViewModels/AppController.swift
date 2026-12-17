import Foundation
import LanTransferDomain
import LanTransferEngine
import LanTransferProtocol
import Observation
import SwiftUI
import UIKit

public enum AppTab: Hashable, Sendable {
    case devices
    case history
    case settings
}

public struct PendingLocalFile: Identifiable, Hashable, Sendable {
    public let id = UUID()
    public let ref: SourceRef
    public let name: String
    public let size: Int64
    /// 修改时间（UTC 毫秒）；与名称、大小一起判断同一文件是否已在列表中（IA-R4）。
    public let mtime: Int64?

    public init(ref: SourceRef, name: String, size: Int64, mtime: Int64? = nil) {
        self.ref = ref
        self.name = name
        self.size = size
        self.mtime = mtime
    }
}

/// 待发送列表中判断“同一文件”的依据：名称、大小与修改时间（暂存副本保留原文件的修改时间）。
private struct PendingFileIdentity: Hashable {
    let name: String
    let size: Int64
    let mtime: Int64?
}

public struct AlertPayload: Identifiable, Sendable {
    public let id = UUID()
    public let title: String
    public let message: String
}

public struct DeviceListItem: Identifiable, Hashable, Sendable {
    public var id: DeviceId { deviceId }
    public let deviceId: DeviceId
    public let displayName: String
    public let deviceType: DeviceType
    public let ipText: String?
    public let port: Int?
    public let isOnline: Bool
    public let isConnected: Bool
    public let isTrusted: Bool
}

/// 会话页对端在 TaskStore 中的任务（含上次运行中已结束的），与引擎内存中的任务合并后显示。
public struct StoredPeerTasks: Sendable {
    public let peer: DeviceId
    public let tasks: [TransferTask]
}

/// 一次暂存（复制或移动到 `OutgoingFileStaging`）的结果。
private struct StagingOutcome: Sendable {
    var refs: [SourceRef] = []
    var failed: Int = 0
    var foldersSkipped: Bool = false
}

/// 一个分享扩展交接批次（文件已移动到发送暂存目录）。
private struct ShareBatch: Sendable {
    let peer: DeviceId
    let text: String?
    let staged: StagingOutcome
    let createdAtUtcMs: Int64
}

/// 全局 SwiftUI 状态控制器（iOS 17 `@Observable` + `@MainActor`），桥接后台 `EngineHost` 与 9 大界面。
@Observable
@MainActor
public final class AppController {
    private static let storedTasksLimit = 500
    private static let storedTasksReloadDelayNs: UInt64 = 300_000_000
    private static let backgroundStopGraceNs: UInt64 = 30_000_000_000
    /// 启动清理只删除创建时间超过该时长的暂存条目，避免误删正在复制、尚未加入列表的文件。
    private static let stagedSweepMinAge: TimeInterval = 3600

    public var snapshot: EngineSnapshot
    public var selectedTab: AppTab = .devices
    public var navigationPath: [DeviceId] = []
    public var showQrSheet: Bool = false
    public var showQrScanner: Bool = false
    public var showManualConnect: Bool = false
    public var quickLookURL: URL?
    public var toastMessage: String?
    public var alertPayload: AlertPayload?
    public var pendingFilesByPeer: [DeviceId: [PendingLocalFile]] = [:]
    public var draftTextByPeer: [DeviceId: String] = [:]
    public var hapticTrigger: Int = 0
    public var lastHapticKind: HapticKind = .light
    public var storedConversationTasks: StoredPeerTasks?
    /// App Group 共享容器是否可用（侧载签名可能缺少该权限，此时系统分享交接不可用）。
    public let isShareContainerAvailable: Bool = AppGroupConfig.isSharedContainerAvailable

    public enum HapticKind: Sendable {
        case light, success, warning, error
    }

    @ObservationIgnored public let engine: EngineHost
    @ObservationIgnored private let networkMonitor: IosNetworkMonitor
    @ObservationIgnored private let database: SqliteDatabase
    @ObservationIgnored private let sourceFiles: IosSourceFiles
    @ObservationIgnored private let clipboard: IosClipboard
    @ObservationIgnored private let notifier: IosNotifier
    @ObservationIgnored private let lifecycle: IosAppLifecycle
    @ObservationIgnored private var fileLocator: IosFileLocator?

    @ObservationIgnored private var started = false
    @ObservationIgnored private var engineStarted = false
    @ObservationIgnored private var toastTask: Task<Void, Never>?

    @ObservationIgnored private var activeConversationPeer: DeviceId?
    @ObservationIgnored private var liveTaskIdsForActivePeer: Set<TransferId> = []
    @ObservationIgnored private var storedTasksReloadTask: Task<Void, Never>?

    @ObservationIgnored private var inBackground = false
    @ObservationIgnored private var stoppedForBackground = false
    @ObservationIgnored private var backgroundStopTask: Task<Void, Never>?

    @ObservationIgnored private var cleanedStagedTaskIds: Set<TransferId> = []
    @ObservationIgnored private var shareInboxBusy = false
    @ObservationIgnored private var shareInboxRescan = false

    public init() {
        let netMon = IosNetworkMonitor()
        let transport = IosTransport()
        let db = SqliteDatabase()
        let recvStorage = IosReceiveStorage()
        let srcFiles = IosSourceFiles()
        let idStore = KeychainIdentityStore()
        let settingsStore = UserDefaultsSettingsStore()
        let clip = IosClipboard()
        let notif = IosNotifier()
        let life = IosAppLifecycle()

        self.networkMonitor = netMon
        self.database = db
        self.sourceFiles = srcFiles
        self.clipboard = clip
        self.notifier = notif
        self.lifecycle = life
        self.engine = EngineHost(
            networkMonitor: netMon,
            transport: transport,
            receiveStorage: recvStorage,
            sourceFiles: srcFiles,
            identityStore: idStore,
            trustStore: db,
            historyStore: db,
            taskStore: db,
            settingsStore: settingsStore,
            clipboard: clip,
            notifier: notif,
            lifecycle: life,
            deviceType: .ios
        )
        self.snapshot = EngineSnapshot(
            identityLoad: nil,
            localInterfaces: [],
            listenPort: nil,
            listenFailed: false,
            discoveryStatus: .stopped,
            discoveredDevices: [],
            trustedDevices: [],
            connectedPeers: [],
            pairingState: .idle,
            pendingOffers: [],
            tasks: [],
            progress: [:],
            history: [],
            settings: Settings(),
            notificationsEnabled: true
        )
        self.fileLocator = IosFileLocator { [weak self] url in
            self?.quickLookURL = url
        }
    }

    public func startIfNeeded() {
        guard !started else { return }
        started = true
        Task {
            await notifier.requestAuthorizationIfNeeded()
            await lifecycle.setExpirationHandler { [weak self] in
                await self?.handleBackgroundGraceExpired()
            }
            // 先订阅快照与提示再启动引擎：启动较慢（例如网络尚未就绪）时界面也能及时显示状态（IA-R5）
            Task { [weak self] in
                guard let self else { return }
                for await snap in await self.engine.observeSnapshots() {
                    self.applySnapshot(snap)
                }
            }
            Task { [weak self] in
                guard let self else { return }
                for await notice in await self.engine.observeNotices() {
                    self.handleNotice(notice)
                }
            }
            networkMonitor.start()
            await engine.start()
            engineStarted = true

            await sweepStagedFiles()
            processShareInbox()
            if inBackground {
                scheduleBackgroundStopIfIdle()
            }
        }
    }

    public func handleScenePhase(_ phase: ScenePhase) {
        switch phase {
        case .active:
            inBackground = false
            backgroundStopTask?.cancel()
            backgroundStopTask = nil
            Task {
                await lifecycle.willEnterForeground()
                await resumeNetworkingOnForeground()
            }
            processShareInbox()
        case .background:
            inBackground = true
            Task {
                await lifecycle.didEnterBackground()
            }
            scheduleBackgroundStopIfIdle()
        default:
            break
        }
    }

    /// 处理 Share Extension 唤起：`lantransfer://share?batch=<uuid>&peer=<hex>`。交接内容一律从 App Group 交接目录读取，
    /// `batch` 只接受标准 UUID，非法值直接忽略。
    public func handleIncomingURL(_ url: URL) {
        guard url.scheme == AppGroupConfig.urlScheme, url.host == "share" else { return }
        if let comps = URLComponents(url: url, resolvingAgainstBaseURL: false),
           let batchId = comps.queryItems?.first(where: { $0.name == "batch" })?.value,
           !AppGroupConfig.isValidBatchId(batchId) {
            return
        }
        processShareInbox()
    }

    /// 扫描 App Group 交接目录并逐批处理、删除；启动、每次回到前台与收到交接 URL 时调用（扩展唤起主应用失败时也不会丢失交接）。
    public func processShareInbox() {
        guard isShareContainerAvailable else { return }
        if shareInboxBusy {
            shareInboxRescan = true
            return
        }
        shareInboxBusy = true
        Task {
            repeat {
                shareInboxRescan = false
                let batches = await AppController.runBlocking { ShareInboxScanner.collectBatches() }
                for batch in batches {
                    await applyShareBatch(batch)
                }
            } while shareInboxRescan
            shareInboxBusy = false
        }
    }

    // MARK: - Derived Properties

    public var localDisplayName: String {
        snapshot.identityLoad?.readyIdentity?.displayName ?? DisplayNameRules.defaultIosName
    }

    public var localDeviceIdSummary: String {
        guard let hex = snapshot.identityLoad?.readyIdentity?.deviceId.hexString.uppercased(), hex.count >= 12 else {
            return "—"
        }
        let a = hex.prefix(4)
        let b = hex.dropFirst(4).prefix(4)
        let c = hex.dropFirst(8).prefix(4)
        return "\(a)-\(b)-\(c)"
    }

    public var unfinishedTaskCount: Int {
        snapshot.tasks.filter { !$0.state.isTerminal }.count
    }

    public var mergedDevices: [DeviceListItem] {
        var result: [DeviceListItem] = []
        var seen = Set<DeviceId>()

        for entry in snapshot.discoveredDevices {
            seen.insert(entry.deviceId)
            result.append(DeviceListItem(
                deviceId: entry.deviceId,
                displayName: entry.announcement.displayName,
                deviceType: entry.announcement.deviceType,
                ipText: entry.ip.description,
                port: Int(entry.announcement.port),
                isOnline: true,
                isConnected: snapshot.connectedPeers.contains(entry.deviceId),
                isTrusted: entry.trusted
            ))
        }

        for trusted in snapshot.trustedDevices where !seen.contains(trusted.deviceId) {
            result.append(DeviceListItem(
                deviceId: trusted.deviceId,
                displayName: trusted.displayName,
                deviceType: trusted.deviceType,
                ipText: trusted.lastAddress?.description,
                port: trusted.lastPort,
                isOnline: snapshot.connectedPeers.contains(trusted.deviceId),
                isConnected: snapshot.connectedPeers.contains(trusted.deviceId),
                isTrusted: true
            ))
        }
        return result
    }

    public func deviceInfo(for peerId: DeviceId) -> DeviceListItem {
        if let found = mergedDevices.first(where: { $0.deviceId == peerId }) {
            return found
        }
        return DeviceListItem(
            deviceId: peerId,
            displayName: peerId.hexString.prefix(8).uppercased(),
            deviceType: .windows,
            ipText: nil,
            port: nil,
            isOnline: snapshot.connectedPeers.contains(peerId),
            isConnected: snapshot.connectedPeers.contains(peerId),
            isTrusted: snapshot.trustedDevices.contains(where: { $0.deviceId == peerId })
        )
    }

    /// 会话页显示的任务：引擎内存中与该对端的任务，加上 TaskStore 中引擎已不再持有的任务，按记录时间排序。
    public func conversationTasks(peer: DeviceId) -> [TransferTask] {
        let live = snapshot.tasks.filter { $0.peer == peer }
        guard let stored = storedConversationTasks, stored.peer == peer, !stored.tasks.isEmpty else {
            return live
        }
        let liveIds = Set(live.map(\.transferId))
        let merged = stored.tasks.filter { !liveIds.contains($0.transferId) } + live
        return merged.sorted { $0.recordedAt.utcMs < $1.recordedAt.utcMs }
    }

    // MARK: - Conversation

    /// 会话页出现：记录当前对端并读取其历史任务。
    public func openConversation(_ peer: DeviceId) {
        activeConversationPeer = peer
        liveTaskIdsForActivePeer = Set(snapshot.tasks.filter { $0.peer == peer }.map(\.transferId))
        if storedConversationTasks?.peer != peer {
            storedConversationTasks = nil
        }
        reloadStoredTasks(peer, delayNs: 0)
    }

    /// 会话页消失：仅当仍是当前对端时清除（切换会话时新页面的出现可能早于旧页面的消失）。
    public func closeConversation(_ peer: DeviceId) {
        guard activeConversationPeer == peer else { return }
        activeConversationPeer = nil
        liveTaskIdsForActivePeer = []
        storedTasksReloadTask?.cancel()
        storedTasksReloadTask = nil
    }

    private func reloadStoredTasks(_ peer: DeviceId, delayNs: UInt64) {
        storedTasksReloadTask?.cancel()
        storedTasksReloadTask = Task { [weak self] in
            if delayNs > 0 {
                try? await Task.sleep(nanoseconds: delayNs)
            }
            guard let self, !Task.isCancelled else { return }
            let tasks = await self.engine.storedTasks(peer: peer, limit: AppController.storedTasksLimit)
            // 快速切换会话时，较早发起的读取可能后完成：只保留当前会话对端的结果
            guard !Task.isCancelled, self.activeConversationPeer == peer else { return }
            self.storedConversationTasks = StoredPeerTasks(peer: peer, tasks: tasks)
        }
    }

    private func reloadActiveStoredTasks() {
        if let peer = activeConversationPeer {
            reloadStoredTasks(peer, delayNs: 0)
        }
    }

    // MARK: - Actions

    public func tapDevice(_ item: DeviceListItem) {
        if item.isTrusted || item.isConnected {
            navigationPath = [item.deviceId]
            Task {
                _ = await engine.sessionManager.open(target: .device(item.deviceId), forcePair: false)
            }
        } else {
            Task {
                if let session = await engine.pairingService.pair(target: .device(item.deviceId), forcePair: false) {
                    navigationPath = [session.peer.deviceId]
                }
            }
        }
    }

    public func connectManually(ip: Ipv4, port: Int) async -> Bool {
        if let session = await engine.pairingService.pair(target: .address(ip: ip, port: port), forcePair: false) {
            showManualConnect = false
            navigationPath = [session.peer.deviceId]
            return true
        }
        return false
    }

    public func handleScannedQr(_ text: String) async -> Bool {
        if let err = await engine.pairingService.pairByQr(text: text) {
            _ = err
            return false
        }
        showQrScanner = false
        triggerHaptic(.success)
        return true
    }

    public func respondPairing(accept: Bool) {
        Task { await engine.pairingService.respondToRequest(accept: accept) }
    }

    public func cancelPairing() {
        Task { await engine.pairingService.cancel() }
    }

    public func respondOffer(transferId: TransferId, accept: Bool) {
        Task { await engine.fileTransferEngine.respondToOffer(transferId: transferId, accept: accept) }
    }

    public func sendText(peer: DeviceId, text: String) async -> TextSendOutcome {
        let outcome = await engine.textService.sendText(peer: peer, text: text)
        if case .sent = outcome {
            draftTextByPeer[peer] = ""
            triggerHaptic(.light)
        }
        return outcome
    }

    public func sendTextAsTxtFile(peer: DeviceId, text: String) {
        // C1.12 / 11.13：文件名与 Android、Windows 一致
        let fileName = "文字_\(LocalDateTime.from(date: Date()).compactTimestamp).txt"
        do {
            // 直接写入发送暂存目录，断点续传与重启后仍可读取，任务结束后随暂存副本一起删除
            let fileURL = try OutgoingFileStaging.newEntryURL(fileName: fileName)
            // 11.13：UTF-8 BOM（EF BB BF）加文字的 UTF-8 字节，让中文 Windows 上按 GBK 猜测编码的程序也能正确识别，避免乱码
            var content = Data([0xEF, 0xBB, 0xBF])
            content.append(StrictUtf8.encode(text))
            try content.write(to: fileURL, options: .atomic)
            let ref = SourceRef(ContainerPaths.encode(fileURL))
            Task {
                let res = await engine.fileTransferEngine.sendFiles(peer: peer, sources: [ref])
                if !AppController.isStarted(res) {
                    AppController.removeStagedFiles([ref])
                }
                handleSendFilesResult(res)
                draftTextByPeer[peer] = ""
            }
        } catch {
            showToast(error.localizedDescription)
        }
    }

    public func retryText(peer: DeviceId, messageId: MessageId) {
        Task { await engine.textService.retry(peer: peer, messageId: messageId) }
    }

    public func pasteToDraft(peer: DeviceId) {
        Task {
            switch await clipboard.readText() {
            case .text(let s):
                draftTextByPeer[peer] = (draftTextByPeer[peer] ?? "") + s
            case .noText:
                showToast(UiText.toastClipboardEmpty)
            case .failed:
                showToast(UiText.toastClipboardFailed)
            }
        }
    }

    public func sendClipboardDirectly(peer: DeviceId) {
        Task {
            switch await clipboard.readText() {
            case .text(let s):
                let res = await sendText(peer: peer, text: s)
                if case .tooLong = res {
                    showToast(UiText.dialogTextTooLong)
                }
            case .noText:
                showToast(UiText.toastClipboardEmpty)
            case .failed:
                showToast(UiText.toastClipboardFailed)
            }
        }
    }

    public func copyTextLossless(_ text: String) {
        Task {
            switch await clipboard.writeText(text) {
            case .ok:
                triggerHaptic(.light)
                showToast(TextRules.containsNul(text) ? UiText.toastCopiedWithNul : UiText.toastCopied)
            case .failed:
                showToast(UiText.toastClipboardFailed)
            }
        }
    }

    public func copyAddress(_ text: String) {
        Task {
            if case .ok = await clipboard.writeText(text) {
                triggerHaptic(.light)
                showToast("\(UiText.toastCopied) \(text)")
            }
        }
    }

    /// 加入待发送列表：先在后台把文件复制到应用内暂存目录（`fileImporter` 返回的安全作用域 URL 离开回调后不能长期访问），
    /// 再按暂存副本统计名称与大小。`ownedCopies` 为真时来源是本应用自己的临时副本（相册导出），移动而不是复制。
    public func addPickedFiles(peer: DeviceId, urls: [URL], ownedCopies: Bool = false) {
        guard !urls.isEmpty else { return }
        let currentCount = pendingFilesByPeer[peer]?.count ?? 0
        if currentCount + urls.count > PendingListRules.maxFiles {
            showToast(UiText.errorTooManyFiles)
            if ownedCopies {
                AppController.removeTemporaryCopies(urls)
            }
            return
        }
        if !ownedCopies {
            showToast(UiText.iosToastPreparingFiles)
        }
        Task {
            let outcome = await AppController.stageForSending(urls, move: ownedCopies)
            await appendStagedFiles(peer: peer, outcome: outcome)
        }
    }

    public func removePendingFile(peer: DeviceId, id: UUID) {
        let removed = (pendingFilesByPeer[peer] ?? []).filter { $0.id == id }.map(\.ref)
        pendingFilesByPeer[peer]?.removeAll { $0.id == id }
        AppController.removeStagedFiles(removed)
    }

    public func clearPendingFiles(peer: DeviceId) {
        let removed = (pendingFilesByPeer[peer] ?? []).map(\.ref)
        pendingFilesByPeer[peer] = []
        AppController.removeStagedFiles(removed)
    }

    public func sendPendingFiles(peer: DeviceId) {
        let items = pendingFilesByPeer[peer] ?? []
        guard !items.isEmpty else { return }
        let sources = items.map(\.ref)
        pendingFilesByPeer[peer] = []
        Task {
            let res = await engine.fileTransferEngine.sendFiles(peer: peer, sources: sources)
            if !AppController.isStarted(res) {
                // 未创建任务：待发送列表已清空，暂存副本不再被引用
                AppController.removeStagedFiles(sources)
            }
            handleSendFilesResult(res)
        }
    }

    public func resumeTask(_ transferId: TransferId) {
        Task { await engine.fileTransferEngine.resumeTask(transferId: transferId) }
    }

    public func cancelTask(_ transferId: TransferId) {
        Task { await engine.fileTransferEngine.cancelTask(transferId: transferId) }
    }

    public func openStoredFile(_ ref: StoredFileRef, mime: String) {
        Task {
            guard let locator = fileLocator else { return }
            let res = await locator.openFile(ref, mime: mime)
            handleLocateResult(res)
        }
    }

    public func revealStoredFile(_ ref: StoredFileRef) {
        Task {
            guard let locator = fileLocator else { return }
            let res = await locator.revealInFolder(ref)
            handleLocateResult(res)
        }
    }

    public func openReceiveDirectory() {
        Task {
            guard let locator = fileLocator else { return }
            let res = await locator.openDirectory(snapshot.settings.receiveDir)
            if res != .ok {
                showToast(UiText.errorReceiveDirInaccessible)
            }
        }
    }

    public func openSystemAppSettings() {
        if let url = URL(string: UIApplication.openSettingsURLString) {
            UIApplication.shared.open(url)
        }
    }

    public func saveDisplayName(_ input: String) async -> NameCheck {
        let check = await engine.updateDisplayName(input)
        if case .ok = check {
            triggerHaptic(.success)
            showToast(UiText.toastNameSaved)
        }
        return check
    }

    public func setThemeMode(_ mode: ThemeMode) {
        Task {
            await engine.updateSettings { cur in
                var next = cur
                next.themeMode = mode
                return next
            }
        }
    }

    public func toggleQuickTheme(currentScheme: ColorScheme) {
        setThemeMode(currentScheme == .dark ? .light : .dark)
    }

    public func setAutoCopy(_ enabled: Bool) {
        Task {
            await engine.updateSettings { cur in
                var next = cur
                next.autoCopyText = enabled
                return next
            }
        }
    }

    public func setAutoAccept(peer: DeviceId, enabled: Bool) {
        Task { await engine.setAutoAccept(peer: peer, enabled: enabled) }
    }

    public func unpair(_ peer: DeviceId) {
        Task {
            if case .failed(let detail) = await engine.pairingService.unpair(peer: peer) {
                // 信任记录未能删除（写库失败）：按存储失败提示（R3）
                handleNotice(.storeFailed(detail: detail))
                return
            }
            navigationPath.removeAll { $0 == peer }
            triggerHaptic(.warning)
        }
    }

    /// 删除会话：解除配对（取消进行中的传输并关闭 Session）、把该对端的任务移出引擎、删除与其的全部文字与文件记录，
    /// 并清空待发送列表与相关暂存副本。已接收的文件保留在磁盘上。
    public func deleteConversation(_ peer: DeviceId) {
        let stagedOfPeer = snapshot.tasks
            .filter { $0.peer == peer && $0.direction == .send }
            .flatMap { $0.files.compactMap(\.sourceRef) }
            .filter { OutgoingFileStaging.owns($0) }
        Task {
            let deleted = await engine.deleteConversation(peer: peer)
            if !deleted {
                // 引擎已发出 storeFailed 提示。信任未能删除时会话仍在：保留待发送列表，不提示“已删除”（IA-R3）
                let trust: any TrustStore = database
                let stillTrusted = await trust.get(peer) != nil
                if stillTrusted {
                    return
                }
            }
            let pendingRefs = (pendingFilesByPeer[peer] ?? []).map(\.ref)
            pendingFilesByPeer[peer] = nil
            AppController.removeStagedFiles(pendingRefs + stagedOfPeer)
            if storedConversationTasks?.peer == peer {
                storedConversationTasks = StoredPeerTasks(peer: peer, tasks: [])
            }
            navigationPath.removeAll { $0 == peer }
            if deleted {
                triggerHaptic(.warning)
                showToast(UiText.toastConversationDeleted)
            }
        }
    }

    public func deleteTextRecord(_ record: TextRecord) {
        Task { await engine.deleteTextRecord(record) }
    }

    public func deleteFileRecord(_ record: FileRecord, deleteLocal: Bool) {
        Task {
            let ok = await engine.deleteFileRecord(record, deleteLocalFile: deleteLocal)
            if !ok {
                showToast(UiText.toastDeleteLocalFailed)
            }
            reloadActiveStoredTasks()
        }
    }

    public func clearAllHistory() {
        let textKeys = Set(snapshot.history.compactMap { record -> TextKey? in
            if case .text(let t) = record {
                return TextKey(peer: t.peer, messageId: t.messageId)
            }
            return nil
        })
        Task {
            // 清空记录后不再重发或回写这些文字的状态（对应 Android 的 forgetAll）
            await engine.textService.forget(keys: textKeys)
            await engine.clearAllHistory()
            reloadActiveStoredTasks()
        }
    }

    public func showToast(_ message: String) {
        toastMessage = message
        toastTask?.cancel()
        toastTask = Task {
            try? await Task.sleep(nanoseconds: 2_300_000_000)
            if !Task.isCancelled {
                toastMessage = nil
            }
        }
    }

    public func triggerHaptic(_ kind: HapticKind) {
        lastHapticKind = kind
        hapticTrigger += 1
    }

    // MARK: - Snapshot, Networking & Staging

    private func applySnapshot(_ snap: EngineSnapshot) {
        snapshot = snap
        trackActivePeerTasks(snap)
        cleanUpFinishedStagedSources(snap.tasks)
        if inBackground {
            scheduleBackgroundStopIfIdle()
        }
    }

    /// D6：当前会话对端的某个任务从引擎内存中消失时，延迟片刻重新读取 TaskStore，保证已结束的文件卡片不会消失。
    private func trackActivePeerTasks(_ snap: EngineSnapshot) {
        guard let peer = activeConversationPeer else { return }
        let ids = Set(snap.tasks.filter { $0.peer == peer }.map(\.transferId))
        let disappeared = !liveTaskIdsForActivePeer.isSubset(of: ids)
        liveTaskIdsForActivePeer = ids
        if disappeared {
            reloadStoredTasks(peer, delayNs: AppController.storedTasksReloadDelayNs)
        }
    }

    /// 发送任务进入终态后删除其暂存副本（终态任务不能再续传）。
    private func cleanUpFinishedStagedSources(_ tasks: [TransferTask]) {
        var refs: [SourceRef] = []
        for task in tasks where task.direction == .send && task.state.isTerminal && !cleanedStagedTaskIds.contains(task.transferId) {
            cleanedStagedTaskIds.insert(task.transferId)
            refs.append(contentsOf: task.files.compactMap(\.sourceRef).filter { OutgoingFileStaging.owns($0) })
        }
        // 只保留仍在引擎中的任务标识，避免集合随运行时间增长
        cleanedStagedTaskIds.formIntersection(tasks.map(\.transferId))
        if !refs.isEmpty {
            AppController.removeStagedFiles(refs)
        }
    }

    /// 启动清理：删除既不在待发送列表、也不被未结束任务引用的暂存副本。
    private func sweepStagedFiles() async {
        let tasks = await engine.fileTransferEngine.allTasks()
        var keep = Set(tasks.filter { !$0.state.isTerminal }.flatMap { $0.files.compactMap(\.sourceRef) })
        for list in pendingFilesByPeer.values {
            keep.formUnion(list.map(\.ref))
        }
        let keepRefs = keep
        let minAge = AppController.stagedSweepMinAge
        await AppController.runBlocking {
            OutgoingFileStaging.sweep(keeping: keepRefs, minAge: minAge)
        }
    }

    /// 是否有需要保持网络的任务（发起中、等待确认、传输中、续传中）；已中断的任务不需要。
    private var hasActiveTransfers: Bool {
        snapshot.tasks.contains { !$0.state.isTerminal && $0.state != .interrupted }
    }

    /// 切到后台且没有进行中的传输时，宽限 30 s 后停止网络；回到前台时取消，并在需要时重新开启。
    private func scheduleBackgroundStopIfIdle() {
        guard inBackground, engineStarted, !stoppedForBackground, backgroundStopTask == nil, !hasActiveTransfers else {
            return
        }
        backgroundStopTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: AppController.backgroundStopGraceNs)
            guard let self, !Task.isCancelled else { return }
            self.backgroundStopTask = nil
            guard self.inBackground, !self.hasActiveTransfers else { return }
            await self.stopNetworkingForBackground()
        }
    }

    /// 后台宽限期（beginBackgroundTask）到期：仍在后台时停止网络并提示；回调排队期间已回到前台时什么都不做（IA-R2）。
    private func handleBackgroundGraceExpired() async {
        guard inBackground else { return }
        backgroundStopTask?.cancel()
        backgroundStopTask = nil
        await stopNetworkingForBackground()
        if inBackground {
            await notifier.notifyBackgroundPaused()
        }
    }

    /// 因进入后台停止网络。停止期间已回到前台（前台的恢复可能已先执行）时重新开启网络，保证前台不会停留在已停止状态（IA-R2）。
    private func stopNetworkingForBackground() async {
        stoppedForBackground = true
        await engine.stopNetworking(reason: .background)
        if !inBackground, stoppedForBackground {
            stoppedForBackground = false
            await engine.restartNetworking()
        }
    }

    /// 回到前台：网络因后台停止或监听已失效时重新开启；发现服务不可用（例如刚授予本地网络权限）时重试发现。
    private func resumeNetworkingOnForeground() async {
        // 启动流程会自行开启网络
        guard engineStarted else { return }
        if stoppedForBackground || snapshot.listenPort == nil {
            stoppedForBackground = false
            await engine.restartNetworking()
            return
        }
        await engine.startNetworking()
        if case .unavailable = snapshot.discoveryStatus, let port = snapshot.listenPort, !snapshot.localInterfaces.isEmpty {
            await engine.discoveryService.start(listenPort: port)
        }
    }

    private func applyShareBatch(_ batch: ShareBatch) async {
        selectedTab = .devices
        navigationPath = [batch.peer]
        if let text = batch.text, !text.isEmpty {
            draftTextByPeer[batch.peer] = text
        }
        await appendStagedFiles(peer: batch.peer, outcome: batch.staged)
    }

    /// 把暂存副本加入待发送列表；无法加入的副本立即删除。
    private func appendStagedFiles(peer: DeviceId, outcome: StagingOutcome) async {
        if outcome.foldersSkipped {
            showToast(UiText.errorFoldersNotSupported)
        }
        if outcome.failed > 0 {
            showToast(UiText.iosErrorFileCopyFailed)
        }
        guard !outcome.refs.isEmpty else { return }

        var statted: [(ref: SourceRef, meta: SourceMeta)] = []
        for ref in outcome.refs {
            switch await sourceFiles.stat(ref) {
            case .success(let meta):
                statted.append((ref: ref, meta: meta))
            case .failure:
                showToast(UiText.errorFileSizeUnknown)
            }
        }

        // 以下没有挂起点：读取列表、去重与写回之间不会插入其他加入操作
        var current = pendingFilesByPeer[peer] ?? []
        // 同一文件再次选入时不重复加入（IA-R4）：与列表中已有的和本批中靠前的按名称、大小与修改时间比对；重复的暂存副本随后删除
        var seen = Set(current.map { PendingFileIdentity(name: $0.name, size: $0.size, mtime: $0.mtime) })
        var pickedItems: [PickedItem] = []
        var metas: [SourceRef: SourceMeta] = [:]
        for item in statted {
            if !item.meta.isDirectory {
                let identity = PendingFileIdentity(name: item.meta.name, size: item.meta.size, mtime: item.meta.mtime)
                if !seen.insert(identity).inserted {
                    continue
                }
            }
            pickedItems.append(PickedItem(ref: item.ref, isDirectory: item.meta.isDirectory))
            metas[item.ref] = item.meta
        }
        let ruleRes = PendingListRules.add(current: current.map(\.ref), incoming: pickedItems)
        if ruleRes.foldersSkipped {
            showToast(UiText.errorFoldersNotSupported)
        }
        if ruleRes.tooMany {
            showToast(UiText.errorTooManyFiles)
            AppController.removeStagedFiles(outcome.refs)
            return
        }
        let existingRefs = Set(current.map(\.ref))
        var added = Set<SourceRef>()
        for ref in ruleRes.list where !existingRefs.contains(ref) {
            if let meta = metas[ref] {
                current.append(PendingLocalFile(ref: ref, name: meta.name, size: meta.size, mtime: meta.mtime))
                added.insert(ref)
            }
        }
        pendingFilesByPeer[peer] = current
        AppController.removeStagedFiles(outcome.refs.filter { !added.contains($0) })
    }

    private nonisolated static func isStarted(_ res: SendFilesResult) -> Bool {
        if case .started = res {
            return true
        }
        return false
    }

    /// 在后台线程执行阻塞的文件操作，避免占用主线程与 Swift 并发协作线程池。
    private nonisolated static func runBlocking<T: Sendable>(_ work: @escaping @Sendable () -> T) async -> T {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                continuation.resume(returning: work())
            }
        }
    }

    private nonisolated static func removeStagedFiles(_ refs: [SourceRef]) {
        let owned = refs.filter { OutgoingFileStaging.owns($0) }
        guard !owned.isEmpty else { return }
        DispatchQueue.global(qos: .utility).async {
            for ref in owned {
                OutgoingFileStaging.remove(ref)
            }
        }
    }

    /// 删除本应用自己的临时副本（相册导出到 `tmp/<UUID>/<文件名>` 的文件及其空目录）。
    private nonisolated static func removeTemporaryCopies(_ urls: [URL]) {
        DispatchQueue.global(qos: .utility).async {
            for url in urls {
                try? FileManager.default.removeItem(at: url)
                AppController.removeEmptyTemporaryParent(of: url)
            }
        }
    }

    private nonisolated static func removeEmptyTemporaryParent(of url: URL) {
        let parent = url.deletingLastPathComponent()
        guard UUID(uuidString: parent.lastPathComponent) != nil,
              let contents = try? FileManager.default.contentsOfDirectory(atPath: parent.path),
              contents.isEmpty else {
            return
        }
        try? FileManager.default.removeItem(at: parent)
    }

    private nonisolated static func stageForSending(_ urls: [URL], move: Bool) async -> StagingOutcome {
        await AppController.runBlocking {
            var outcome = StagingOutcome()
            for url in urls {
                let accessed = url.startAccessingSecurityScopedResource()
                defer {
                    if accessed {
                        url.stopAccessingSecurityScopedResource()
                    }
                }
                let isDirectory = (try? url.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) ?? false
                if isDirectory {
                    outcome.foldersSkipped = true
                    continue
                }
                do {
                    let staged = try OutgoingFileStaging.stage(url, move: move)
                    outcome.refs.append(SourceRef(ContainerPaths.encode(staged)))
                    if move {
                        AppController.removeEmptyTemporaryParent(of: url)
                    }
                } catch {
                    outcome.failed += 1
                }
            }
            return outcome
        }
    }

    // MARK: - Notice & Result Handling

    private func handleNotice(_ notice: EngineNotice) {
        switch notice {
        case .pairingFinished(let done, let failure):
            if let f = failure, isSecurityFailure(f) {
                triggerHaptic(.error)
                alertPayload = AlertPayload(title: UiText.securityTitle, message: UiTextMapper.openFailure(f))
                return
            }
            let peerName = snapshot.trustedDevices.first(where: { $0.deviceId == done.peer })?.displayName
            showToast(UiTextMapper.pairingResult(done, peerName: peerName, failure: failure))
            if done.result == .success {
                triggerHaptic(.success)
                showQrSheet = false
                showManualConnect = false
                navigationPath = [done.peer]
            } else {
                triggerHaptic(.warning)
            }

        case .pairingAutoRejected:
            break

        case .inboundFailure(let failure):
            triggerHaptic(.error)
            switch failure {
            case .versionIncompatible(let loc, let rem):
                alertPayload = AlertPayload(
                    title: UiText.errorVersionIncompatible,
                    message: UiText.labelVersionDetail(local: loc.description, remote: rem.description)
                )
            case .handshakeAuthFailed:
                alertPayload = AlertPayload(title: UiText.securityTitle, message: UiText.securityAuthFailed)
            case .keyMismatch(let peerName):
                alertPayload = AlertPayload(title: UiText.securityTitle, message: UiText.securityKeyMismatch(peer: peerName))
            }

        case .storeFailed:
            showToast(UiText.bannerHistoryStoreFailed)

        case .peerUnpaired:
            showToast(UiText.errorPeerUnpaired)
        }
    }

    private func isSecurityFailure(_ failure: OpenFailure) -> Bool {
        switch failure {
        case .keyMismatch, .handshakeAuthFailed, .fingerprintMismatch, .versionIncompatible:
            return true
        default:
            return false
        }
    }

    private func handleSendFilesResult(_ res: SendFilesResult) {
        switch res {
        case .started:
            triggerHaptic(.light)
        case .empty:
            break
        case .tooManyFiles:
            showToast(UiText.errorTooManyFiles)
        case .foldersNotSupported:
            showToast(UiText.errorFoldersNotSupported)
        case .unreadable(let detail):
            showToast(detail)
        case .connectFailed(let f):
            showToast(UiTextMapper.openFailure(f))
        }
    }

    private func handleLocateResult(_ res: LocateResult) {
        switch res {
        case .ok: break
        case .notFound: showToast(UiText.errorFileNotFound)
        case .noHandler: showToast(UiText.errorNoFileHandler)
        case .noFileManager, .noAccess: showToast(UiText.errorReceiveDirInaccessible)
        }
    }
}

/// 扫描 App Group 交接目录（`share-inbox/<UUID>/manifest.json`），把文件移动到发送暂存目录并删除整个批次。
/// 在后台线程运行。
private enum ShareInboxScanner {
    /// 没有 manifest 的批次可能仍在写入，超过该时长才当作残留删除。
    static let incompleteBatchMaxAge: TimeInterval = 3600

    static func collectBatches() -> [ShareBatch] {
        guard let inbox = AppGroupConfig.shareInboxDirectoryURL() else { return [] }
        let fm = FileManager.default
        guard let dirs = try? fm.contentsOfDirectory(at: inbox, includingPropertiesForKeys: [.creationDateKey]) else {
            return []
        }
        var batches: [ShareBatch] = []
        for dir in dirs {
            let name = dir.lastPathComponent
            guard AppGroupConfig.isValidBatchId(name) else { continue }
            let manifestURL = dir.appendingPathComponent("manifest.json", isDirectory: false)
            guard let data = try? Data(contentsOf: manifestURL) else {
                let created = (try? dir.resourceValues(forKeys: [.creationDateKey]).creationDate) ?? .distantPast
                if Date().timeIntervalSince(created) > incompleteBatchMaxAge {
                    try? fm.removeItem(at: dir)
                }
                continue
            }
            // 读到 manifest 后无论内容是否有效，本批次处理完都整体删除
            defer { try? fm.removeItem(at: dir) }
            guard let manifest = try? JSONDecoder().decode(ShareHandoverManifest.self, from: data),
                  manifest.batchId.caseInsensitiveCompare(name) == .orderedSame,
                  let peerBytes = decodeHex(manifest.peerHex),
                  let peer = DeviceId(bytes: peerBytes) else {
                continue
            }
            var staged = StagingOutcome()
            for path in manifest.filePaths {
                guard let source = resolveSharedFile(path, in: dir), fm.fileExists(atPath: source.path) else {
                    staged.failed += 1
                    continue
                }
                do {
                    let dst = try OutgoingFileStaging.stage(source, move: true)
                    staged.refs.append(SourceRef(ContainerPaths.encode(dst)))
                } catch {
                    staged.failed += 1
                }
            }
            batches.append(ShareBatch(peer: peer, text: manifest.text, staged: staged, createdAtUtcMs: manifest.createdAtUtcMs))
        }
        return batches.sorted { $0.createdAtUtcMs < $1.createdAtUtcMs }
    }

    /// manifest 中的文件位置：当前扩展写入批次内相对路径 `<序号>/<文件名>`；旧版扩展写入绝对路径（文件位于批次根目录）。
    /// 只接受这两种形式，拒绝任何可能指向批次目录之外的路径。
    static func resolveSharedFile(_ path: String, in dir: URL) -> URL? {
        if path.hasPrefix("/") {
            let fileName = URL(fileURLWithPath: path).lastPathComponent
            guard isPlainName(fileName), fileName != "manifest.json" else { return nil }
            return dir.appendingPathComponent(fileName, isDirectory: false)
        }
        let parts = path.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
        guard parts.count == 2,
              !parts[0].isEmpty,
              parts[0].allSatisfy({ $0.isASCII && $0.isNumber }),
              isPlainName(parts[1]) else {
            return nil
        }
        return dir.appendingPathComponent(parts[0], isDirectory: true).appendingPathComponent(parts[1], isDirectory: false)
    }

    private static func isPlainName(_ name: String) -> Bool {
        !name.isEmpty && name != "." && name != ".." && !name.contains("/")
    }

    private static func decodeHex(_ s: String) -> Data? {
        let chars = Array(s.utf8)
        guard chars.count % 2 == 0 else { return nil }
        func nib(_ c: UInt8) -> UInt8? {
            switch c {
            case 48...57: return c - 48
            case 97...102: return c - 97 + 10
            case 65...70: return c - 65 + 10
            default: return nil
            }
        }
        var out: [UInt8] = []
        var i = 0
        while i < chars.count {
            guard let hi = nib(chars[i]), let lo = nib(chars[i + 1]) else { return nil }
            out.append((hi << 4) | lo)
            i += 2
        }
        return Data(out)
    }
}
