import Foundation
import LanTransferDomain
import LanTransferEngine
import LanTransferProtocol
import UIKit
import UserNotifications

/// iOS 系统剪贴板端口：写入后执行逐码点读回校验（需求 13.3）。
public final class IosClipboard: ClipboardPort, @unchecked Sendable {
    public init() {}

    public func readText() async -> ClipRead {
        await MainActor.run {
            if let text = UIPasteboard.general.string {
                return .text(text)
            }
            return .noText
        }
    }

    public func writeText(_ text: String) async -> ClipWrite {
        await MainActor.run {
            UIPasteboard.general.string = text
            let readBack = UIPasteboard.general.string
            return (readBack == text) ? .ok : .failed
        }
    }
}

/// iOS 文件预览与定位端口：预览回调交由 SwiftUI 弹出 QuickLook，目录定位使用 `shareddocuments://` 打开系统“文件”App。
public final class IosFileLocator: FileLocator, @unchecked Sendable {
    private let onQuickLook: @MainActor @Sendable (URL) -> Void

    public init(onQuickLook: @escaping @MainActor @Sendable (URL) -> Void) {
        self.onQuickLook = onQuickLook
    }

    public func openFile(_ ref: StoredFileRef, mime: String) async -> LocateResult {
        let url = ContainerPaths.resolve(ref.value)
        guard FileManager.default.fileExists(atPath: url.path) else {
            return .notFound
        }
        await MainActor.run {
            onQuickLook(url)
        }
        return .ok
    }

    public func revealInFolder(_ ref: StoredFileRef) async -> LocateResult {
        let url = ContainerPaths.resolve(ref.value)
        guard FileManager.default.fileExists(atPath: url.path) else {
            return .notFound
        }
        return await openFilesApp(directoryURL: url.deletingLastPathComponent())
    }

    public func openDirectory(_ dir: DirRef) async -> LocateResult {
        let dirURL: URL
        switch dir {
        case .default:
            dirURL = IosReceiveStorage.defaultReceiveDirectoryURL()
        case .path(let path):
            dirURL = URL(fileURLWithPath: path, isDirectory: true)
        case .tree(let uri):
            dirURL = URL(string: uri) ?? IosReceiveStorage.defaultReceiveDirectoryURL()
        }
        try? FileManager.default.createDirectory(at: dirURL, withIntermediateDirectories: true)
        return await openFilesApp(directoryURL: dirURL)
    }

    private func openFilesApp(directoryURL: URL) async -> LocateResult {
        let rawPath = directoryURL.absoluteString
        let filesScheme = rawPath.replacingOccurrences(of: "file://", with: "shareddocuments://")
        guard let targetURL = URL(string: filesScheme) else { return .noFileManager }
        let opened = await openURLOnMain(targetURL)
        return opened ? .ok : .noFileManager
    }

    @MainActor
    private func openURLOnMain(_ url: URL) async -> Bool {
        await UIApplication.shared.open(url)
    }
}

/// iOS 本地通知端口（`UNUserNotificationCenter`）。
public final class IosNotifier: Notifier, @unchecked Sendable {
    public init() {}

    public func requestAuthorizationIfNeeded() async {
        _ = try? await UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound, .badge])
    }

    public func isEnabled() async -> Bool {
        let settings = await UNUserNotificationCenter.current().notificationSettings()
        return settings.authorizationStatus == .authorized || settings.authorizationStatus == .provisional
    }

    public func notifyText(key: NotifyKey, peerName: String, preview: String) async {
        await post(id: identifier(for: key), title: UiText.notifyTextTitle(peer: peerName), body: preview)
    }

    public func notifyFileCompleted(key: NotifyKey, peerName: String, fileName: String, file: StoredFileRef) async {
        await post(id: identifier(for: key), title: UiText.notifyFileDoneTitle(peer: peerName), body: fileName)
    }

    public func notifyRequest(key: NotifyKey, peerName: String, kind: RequestKind, fileCount: Int?) async {
        switch kind {
        case .pairing:
            await post(id: identifier(for: key), title: UiText.notifyPairReqTitle, body: UiText.notifyPairReqBody(peer: peerName))
        case .fileOffer:
            await post(id: identifier(for: key), title: UiText.notifyFileReqTitle, body: UiText.notifyFileReqBody(peer: peerName, count: fileCount ?? 1))
        }
    }

    public func notifyProblem(key: NotifyKey, peerName: String, fileName: String?, status: String) async {
        let body = fileName.map { "\($0)：\(status)" } ?? status
        await post(id: identifier(for: key), title: UiText.notifyProblemTitle(peer: peerName), body: body)
    }

    public func notifyBackgroundPaused() async {
        await post(id: "bg-paused", title: UiText.appName, body: UiText.iosNotifyBgPaused)
    }

    public func cancel(key: NotifyKey) async {
        UNUserNotificationCenter.current().removeDeliveredNotifications(withIdentifiers: [identifier(for: key)])
    }

    private func post(id: String, title: String, body: String) async {
        guard await isEnabled() else { return }
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        content.sound = .default
        let req = UNNotificationRequest(identifier: id, content: content, trigger: nil)
        try? await UNUserNotificationCenter.current().add(req)
    }

    private func identifier(for key: NotifyKey) -> String {
        switch key {
        case .text(let p, let m): return "text-\(p.hexString)-\(m.hexString)"
        case .pairingRequest(let p): return "pair-\(p.hexString)"
        case .transfer(let t): return "transfer-\(t.hexString)"
        case .file(let t, let idx): return "file-\(t.hexString)-\(idx)"
        }
    }
}

/// 在主线程持有 `beginBackgroundTask` 标识：到期回调中必须同步调用 `endBackgroundTask`，否则系统会直接终止应用。
@MainActor
private final class BackgroundTaskHandle {
    private var taskId: UIBackgroundTaskIdentifier = .invalid

    var isRunning: Bool {
        taskId != .invalid
    }

    func begin(name: String, onExpired: @escaping @MainActor @Sendable () -> Void) {
        end()
        // 系统在主线程调用到期回调
        taskId = UIApplication.shared.beginBackgroundTask(withName: name) { [weak self] in
            let handle = self
            MainActor.assumeIsolated {
                onExpired()
                handle?.end()
            }
        }
    }

    func end() {
        let current = taskId
        taskId = .invalid
        if current != .invalid {
            UIApplication.shared.endBackgroundTask(current)
        }
    }
}

/// iOS 前后台与防熄屏协调器：传输期间保持亮屏；切后台（或在后台开始传输）时申请 `beginBackgroundTask` 宽限期，
/// 到期时同步结束后台任务并异步优雅暂停传输。
public actor IosAppLifecycle: AppLifecycle {
    private var background: Bool = false
    private var transferActive: Bool = false
    private var graceExpired: Bool = false
    private var bgTask: BackgroundTaskHandle?
    private var onBackgroundExpiring: (@Sendable () async -> Void)?

    public init() {}

    public func setExpirationHandler(_ handler: @escaping @Sendable () async -> Void) {
        onBackgroundExpiring = handler
    }

    public func isInBackground() -> Bool {
        background
    }

    public func setTransferActive(_ active: Bool) async {
        transferActive = active
        await MainActor.run {
            UIApplication.shared.isIdleTimerDisabled = active
        }
        if !active {
            await endBackgroundTaskIfNeeded()
        } else if background && bgTask == nil && !graceExpired {
            await beginBackgroundGracePeriod()
        }
    }

    public func didEnterBackground() async {
        background = true
        graceExpired = false
        if transferActive {
            await beginBackgroundGracePeriod()
        }
    }

    public func willEnterForeground() async {
        background = false
        graceExpired = false
        await endBackgroundTaskIfNeeded()
    }

    private func beginBackgroundGracePeriod() async {
        await endBackgroundTaskIfNeeded()
        let handle = await MainActor.run { () -> BackgroundTaskHandle in
            let created = BackgroundTaskHandle()
            created.begin(name: "LanTransferActive") { [weak self] in
                guard let lifecycle = self else { return }
                Task { await lifecycle.handleBackgroundExpired() }
            }
            return created
        }
        // 等待主线程期间可能有另一次调用（didEnterBackground 与 setTransferActive(true) 交错）已登记了句柄，
        // 或已回到前台 / 传输已结束：结束这次新建的后台任务，不能覆盖仍在运行的句柄（否则它永远不会结束，系统会终止应用，IA-R1）
        if bgTask != nil || !background || !transferActive || graceExpired {
            await handle.end()
            return
        }
        bgTask = handle
    }

    /// 到期回调已在主线程同步结束后台任务，这里只做异步收尾。
    private func handleBackgroundExpired() async {
        if let handle = bgTask {
            let running = await handle.isRunning
            if !running {
                bgTask = nil
            }
        }
        // 回调排队期间可能已回到前台：这时不能停止网络（IA-R2）
        guard background else { return }
        graceExpired = true
        await onBackgroundExpiring?()
    }

    private func endBackgroundTaskIfNeeded() async {
        guard let handle = bgTask else { return }
        bgTask = nil
        await handle.end()
    }
}
