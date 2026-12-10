import Foundation

/// App Group 共享配置与主应用 / Share Extension 交接模型（自动兼容个人开发账号无 App Group 容器场景）。
public enum AppGroupConfig: Sendable {
    public static let groupId = "group.com.lantransfer.app"
    public static let urlScheme = "lantransfer"

    /// 签名包含 App Group 权限时返回共享容器；侧载等场景系统不提供容器时返回 nil。
    public static func groupContainerURL() -> URL? {
        FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: groupId)
    }

    /// App Group 共享容器是否可用：不可用时主应用与分享扩展各自只能访问自己的沙盒，系统分享交接无法工作。
    public static var isSharedContainerAvailable: Bool {
        groupContainerURL() != nil
    }

    public static func sharedContainerURL() -> URL {
        if let groupURL = groupContainerURL() {
            return groupURL
        }
        return FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
    }

    public static func databaseURL() -> URL {
        let dir = sharedContainerURL().appendingPathComponent("LanTransfer", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("lantransfer.db")
    }

    /// 分享交接暂存目录；仅在 App Group 共享容器可用时返回，避免主应用与扩展各写各的目录导致交接静默丢失。
    public static func shareInboxDirectoryURL() -> URL? {
        guard let groupURL = groupContainerURL() else { return nil }
        let dir = groupURL.appendingPathComponent("share-inbox", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    /// 交接批次标识只接受标准 UUID 文本，拒绝包含 `/`、`..` 等可用于路径穿越的值。
    public static func isValidBatchId(_ value: String) -> Bool {
        guard value.count == 36, let parsed = UUID(uuidString: value) else { return false }
        return parsed.uuidString.caseInsensitiveCompare(value) == .orderedSame
    }

    public static func userDefaults() -> UserDefaults {
        UserDefaults(suiteName: groupId) ?? .standard
    }
}

public struct ShareHandoverManifest: Codable, Sendable {
    public let batchId: String
    public let peerHex: String
    public let text: String?
    public let filePaths: [String]
    public let createdAtUtcMs: Int64

    public init(batchId: String, peerHex: String, text: String?, filePaths: [String], createdAtUtcMs: Int64) {
        self.batchId = batchId
        self.peerHex = peerHex
        self.text = text
        self.filePaths = filePaths
        self.createdAtUtcMs = createdAtUtcMs
    }
}
