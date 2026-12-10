import Foundation
import LanTransferDomain
import LanTransferEngine
import LanTransferProtocol
import UniformTypeIdentifiers

/// 应用沙盒内文件引用的可迁移编码：保存为 `<根目录前缀><相对路径>`（如 `docs:LanTransfer/a.txt`），
/// 应用更新或重装导致容器路径（`.../Application/<UUID>/`）变化后仍能解析；同时兼容读取旧版本保存的绝对路径。
enum ContainerPaths {
    enum Root: CaseIterable {
        case documents
        case applicationSupport
        case caches
        case temporary

        var prefix: String {
            switch self {
            case .documents: return "docs:"
            case .applicationSupport: return "support:"
            case .caches: return "caches:"
            case .temporary: return "tmp:"
            }
        }

        var url: URL {
            let fm = FileManager.default
            switch self {
            case .documents:
                return fm.urls(for: .documentDirectory, in: .userDomainMask).first ?? fm.temporaryDirectory
            case .applicationSupport:
                return fm.urls(for: .applicationSupportDirectory, in: .userDomainMask).first ?? fm.temporaryDirectory
            case .caches:
                return fm.urls(for: .cachesDirectory, in: .userDomainMask).first ?? fm.temporaryDirectory
            case .temporary:
                return fm.temporaryDirectory
            }
        }
    }

    /// 把沙盒内文件编码为根目录前缀 + 相对路径；不在已知根目录下的路径（例如用户自选目录）原样保存为绝对路径。
    static func encode(_ url: URL) -> String {
        let paths = pathForms(url)
        for root in Root.allCases {
            for base in pathForms(root.url) {
                let basePrefix = base.hasSuffix("/") ? base : base + "/"
                for path in paths where path.hasPrefix(basePrefix) {
                    return root.prefix + String(path.dropFirst(basePrefix.count))
                }
            }
        }
        return url.standardizedFileURL.path
    }

    /// 解析 `encode` 的结果；旧版本保存的绝对路径与 `file://` URL 在原位置不存在时改挂到当前容器。
    static func resolve(_ raw: String) -> URL {
        for root in Root.allCases where raw.hasPrefix(root.prefix) {
            return root.url.appendingPathComponent(String(raw.dropFirst(root.prefix.count)), isDirectory: false)
        }
        if raw.hasPrefix("file://"), let url = URL(string: raw) {
            return relocatedLegacy(url)
        }
        return relocatedLegacy(URL(fileURLWithPath: raw))
    }

    /// 同一路径的两种写法（`/private/var/...` 与 `/var/...`），用于前缀比较。
    private static func pathForms(_ url: URL) -> [String] {
        let plain = url.standardizedFileURL.path
        let resolved = url.resolvingSymlinksInPath().path
        return plain == resolved ? [plain] : [plain, resolved]
    }

    /// 旧版本保存的绝对路径：应用更新或重装后容器目录（`.../Application/<UUID>/`）可能变化，
    /// 原位置不存在时取容器 UUID 之后的相对部分，改挂到当前容器。
    private static func relocatedLegacy(_ url: URL) -> URL {
        let path = url.path
        guard path.hasPrefix("/"), !FileManager.default.fileExists(atPath: path),
              let container = path.range(of: "/Application/[0-9A-Fa-f-]{36}/", options: .regularExpression) else {
            return url
        }
        let relative = String(path[container.upperBound...])
        return URL(fileURLWithPath: NSHomeDirectory(), isDirectory: true).appendingPathComponent(relative, isDirectory: false)
    }
}

/// iOS 文件接收存储：最终文件落盘至 `Documents/LanTransfer`（自动在系统“文件”App 可见），未完成的 `.part` 临时文件
/// 隔离在 `Library/Application Support/lantransfer-tmp`（不会被系统清理缓存时删除，且排除在备份之外）。
public final class IosReceiveStorage: ReceiveStorage, @unchecked Sendable {
    public let fsProfile: FsProfile = .ios

    public init() {}

    public static func defaultReceiveDirectoryURL() -> URL {
        ContainerPaths.Root.documents.url.appendingPathComponent("LanTransfer", isDirectory: true)
    }

    public static func tempDirectoryURL() -> URL {
        ContainerPaths.Root.applicationSupport.url.appendingPathComponent("lantransfer-tmp", isDirectory: true)
    }

    /// 旧版本的临时目录（`Library/Caches/lantransfer-tmp`）：其中的文件仍可续传，并参与过期清理。
    static func legacyTempDirectoryURL() -> URL {
        ContainerPaths.Root.caches.url.appendingPathComponent("lantransfer-tmp", isDirectory: true)
    }

    private static func createTempDirectory() throws -> URL {
        var url = tempDirectoryURL()
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? url.setResourceValues(values)
        return url
    }

    private func resolveDirectory(_ dir: DirRef) -> URL {
        switch dir {
        case .default:
            return Self.defaultReceiveDirectoryURL()
        case .path(let path):
            return URL(fileURLWithPath: path, isDirectory: true)
        case .tree(let uri):
            return URL(string: uri) ?? Self.defaultReceiveDirectoryURL()
        }
    }

    public func probe(_ dir: DirRef) -> DirStatus {
        let url = resolveDirectory(dir)
        let fm = FileManager.default
        var isDir: ObjCBool = false
        if fm.fileExists(atPath: url.path, isDirectory: &isDir) {
            return (isDir.boolValue && fm.isWritableFile(atPath: url.path)) ? .usable : .notWritable
        }
        return ensureDirectory(dir) ? .usable : .cannotCreate
    }

    public func ensureDirectory(_ dir: DirRef) -> Bool {
        let url = resolveDirectory(dir)
        do {
            try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
            _ = try Self.createTempDirectory()
            return true
        } catch {
            return false
        }
    }

    public func isWritable(_ dir: DirRef) -> Bool {
        probe(dir) == .usable
    }

    public func freeSpace(_ dir: DirRef) -> Int64? {
        let url = resolveDirectory(dir)
        let target = FileManager.default.fileExists(atPath: url.path) ? url : url.deletingLastPathComponent()
        if let values = try? target.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]),
           let cap = values.volumeAvailableCapacityForImportantUsage {
            return cap
        }
        if let attrs = try? FileManager.default.attributesOfFileSystem(forPath: target.path),
           let free = attrs[.systemFreeSize] as? NSNumber {
            return free.int64Value
        }
        return nil
    }

    public func exists(_ dir: DirRef, name: String) -> Bool {
        let fileURL = resolveDirectory(dir).appendingPathComponent(name)
        return FileManager.default.fileExists(atPath: fileURL.path)
    }

    public func createTemp(dir: DirRef, task: TransferId, index: Int) -> TempRef {
        let tempDir = (try? Self.createTempDirectory()) ?? Self.tempDirectoryURL()
        let fileName = ".lt-\(task.hexString)-\(index).part"
        let url = tempDir.appendingPathComponent(fileName)
        if !FileManager.default.fileExists(atPath: url.path) {
            FileManager.default.createFile(atPath: url.path, contents: nil)
        }
        return TempRef(ContainerPaths.encode(url))
    }

    public func openTempForWrite(_ ref: TempRef, offset: Int64) -> Result<any TempWriter, IoError> {
        let url = ContainerPaths.resolve(ref.value)
        do {
            if !FileManager.default.fileExists(atPath: url.path) {
                FileManager.default.createFile(atPath: url.path, contents: nil)
            }
            let writer = try FileHandleTempWriter(url: url, offset: offset)
            return .success(writer)
        } catch {
            return .failure(IoError(error.localizedDescription))
        }
    }

    public func openTempForRead(_ ref: TempRef) -> Result<any ChunkReader, IoError> {
        let url = ContainerPaths.resolve(ref.value)
        do {
            let reader = try FileHandleChunkReader(url: url, offset: 0, securityScoped: false)
            return .success(reader)
        } catch {
            return .failure(IoError(error.localizedDescription))
        }
    }

    public func tempSize(_ ref: TempRef) -> Int64? {
        let url = ContainerPaths.resolve(ref.value)
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
              let size = attrs[.size] as? NSNumber else {
            return nil
        }
        return size.int64Value
    }

    public func deleteTemp(_ ref: TempRef) {
        try? FileManager.default.removeItem(at: ContainerPaths.resolve(ref.value))
    }

    public func listTemps() -> [TempInfo] {
        var result: [TempInfo] = []
        for tempDir in [Self.tempDirectoryURL(), Self.legacyTempDirectoryURL()] {
            guard let urls = try? FileManager.default.contentsOfDirectory(at: tempDir, includingPropertiesForKeys: [.contentModificationDateKey]) else {
                continue
            }
            for url in urls {
                let name = url.lastPathComponent
                guard name.hasPrefix(".lt-"), name.hasSuffix(".part") else { continue }
                let modDate = (try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? Date.distantPast
                let ms = Int64(modDate.timeIntervalSince1970 * 1000.0)
                let parts = name.dropFirst(4).dropLast(5).split(separator: "-")
                let tid = parts.first.flatMap { Self.parseHex16(String($0)) }.flatMap(TransferId.init(bytes:))
                result.append(TempInfo(ref: TempRef(ContainerPaths.encode(url)), transferId: tid, lastWriteUtcMs: ms))
            }
        }
        return result
    }

    public func commitTemp(_ ref: TempRef, dir: DirRef, finalName: String, mtime: Int64?) -> CommitResult {
        guard ensureDirectory(dir) else {
            return .failed(detail: "无法创建接收目录")
        }
        let srcURL = ContainerPaths.resolve(ref.value)
        let dstDir = resolveDirectory(dir)
        let dstURL = dstDir.appendingPathComponent(finalName)
        do {
            try FileManager.default.moveItem(at: srcURL, to: dstURL)
            if let mtime, mtime > 0 {
                let modDate = Date(timeIntervalSince1970: TimeInterval(mtime) / 1000.0)
                try? FileManager.default.setAttributes([.modificationDate: modDate], ofItemAtPath: dstURL.path)
            }
            let displayPath = "我的 iPhone / 局域网传输 / \(finalName)"
            return .ok(finalName: finalName, fullPath: displayPath, storedRef: StoredFileRef(ContainerPaths.encode(dstURL)))
        } catch {
            return .failed(detail: error.localizedDescription)
        }
    }

    public func deleteStoredFile(_ ref: StoredFileRef) -> Bool {
        do {
            try FileManager.default.removeItem(at: ContainerPaths.resolve(ref.value))
            return true
        } catch {
            return false
        }
    }

    private static func parseHex16(_ s: String) -> Data? {
        let chars = Array(s.utf8)
        guard chars.count == 32 else { return nil }
        func nib(_ c: UInt8) -> UInt8? {
            switch c {
            case 48...57: return c - 48
            case 97...102: return c - 97 + 10
            case 65...70: return c - 65 + 10
            default: return nil
            }
        }
        var bytes: [UInt8] = []
        bytes.reserveCapacity(16)
        var i = 0
        while i < 32 {
            guard let hi = nib(chars[i]), let lo = nib(chars[i + 1]) else { return nil }
            bytes.append((hi << 4) | lo)
            i += 2
        }
        return Data(bytes)
    }
}

/// iOS 源文件读取端口（读取 `OutgoingFileStaging` 暂存副本、应用沙盒内文件与旧版本保存的路径）。
public final class IosSourceFiles: SourceFiles, @unchecked Sendable {
    public init() {}

    public func stat(_ ref: SourceRef) async -> Result<SourceMeta, IoError> {
        let url = ContainerPaths.resolve(ref.value)
        let accessed = url.startAccessingSecurityScopedResource()
        defer { if accessed { url.stopAccessingSecurityScopedResource() } }

        do {
            let values = try url.resourceValues(forKeys: [.isDirectoryKey, .fileSizeKey, .contentModificationDateKey, .contentTypeKey, .nameKey])
            let isDir = values.isDirectory ?? false
            let size = Int64(values.fileSize ?? 0)
            let mtime = values.contentModificationDate.map { Int64($0.timeIntervalSince1970 * 1000.0) }
            let mime = values.contentType?.preferredMIMEType ?? SourceMeta.octetStream
            let name = values.name ?? url.lastPathComponent
            return .success(SourceMeta(name: name, size: size, mtime: mtime, mime: mime, isDirectory: isDir))
        } catch {
            return .failure(IoError(error.localizedDescription))
        }
    }

    public func openForRead(_ ref: SourceRef, offset: Int64) async -> Result<any ChunkReader, IoError> {
        let url = ContainerPaths.resolve(ref.value)
        do {
            let reader = try FileHandleChunkReader(url: url, offset: offset, securityScoped: true)
            return .success(reader)
        } catch {
            return .failure(IoError(error.localizedDescription))
        }
    }
}

/// 待发送文件的应用内副本：`fileImporter` 选取的安全作用域文件、相册导出文件、分享扩展交接文件与“转为 txt 发送”的文字，
/// 在加入待发送列表前复制（或移动）到 `Library/Application Support/lantransfer-outgoing/<UUID>/<原文件名>`，
/// 使离开选取界面、断点续传与应用重启后仍可读取；发送任务进入终态、从待发送列表移除或启动清理时删除。
public enum OutgoingFileStaging {
    private static let directoryName = "lantransfer-outgoing"

    public static func directoryURL() -> URL {
        ContainerPaths.Root.applicationSupport.url.appendingPathComponent(directoryName, isDirectory: true)
    }

    /// 新建一个暂存条目目录并返回其中目标文件的 URL（沿用原文件名，保证对端看到的名称不变）。
    public static func newEntryURL(fileName: String) throws -> URL {
        var root = directoryURL()
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? root.setResourceValues(values)
        let entry = root.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: entry, withIntermediateDirectories: false)
        return entry.appendingPathComponent(sanitizedFileName(fileName), isDirectory: false)
    }

    /// 把 `source` 复制为新的暂存副本；`move` 为真（来源是本应用自己的临时副本）时优先移动，失败再复制。
    /// 调用方负责安全作用域访问；复制经 `NSFileCoordinator` 协调，以便读取尚未下载到本机的文件提供方文件。
    public static func stage(_ source: URL, move: Bool) throws -> URL {
        let dst = try newEntryURL(fileName: source.lastPathComponent)
        do {
            if move, (try? FileManager.default.moveItem(at: source, to: dst)) != nil {
                return dst
            }
            try coordinatedCopy(from: source, to: dst)
            if move {
                try? FileManager.default.removeItem(at: source)
            }
            return dst
        } catch {
            try? FileManager.default.removeItem(at: dst.deletingLastPathComponent())
            throw error
        }
    }

    /// 引用是否指向暂存副本（`<暂存目录>/<UUID>/<文件名>`）。
    public static func owns(_ ref: SourceRef) -> Bool {
        entryId(of: ref) != nil
    }

    /// 删除暂存副本及其条目目录；非暂存引用直接忽略。
    public static func remove(_ ref: SourceRef) {
        guard let entry = entryId(of: ref) else { return }
        try? FileManager.default.removeItem(at: directoryURL().appendingPathComponent(entry, isDirectory: true))
    }

    /// 启动清理：删除未被 `keeping` 引用、且创建时间早于 `minAge` 秒的暂存条目（避免误删刚刚暂存、尚未加入列表的文件）。
    public static func sweep(keeping: Set<SourceRef>, minAge: TimeInterval) {
        let fm = FileManager.default
        guard let entries = try? fm.contentsOfDirectory(at: directoryURL(), includingPropertiesForKeys: [.creationDateKey]) else {
            return
        }
        let keep = Set(keeping.compactMap { entryId(of: $0) })
        let now = Date()
        for entry in entries {
            let name = entry.lastPathComponent
            guard UUID(uuidString: name) != nil, !keep.contains(name) else { continue }
            let created = (try? entry.resourceValues(forKeys: [.creationDateKey]).creationDate) ?? .distantPast
            guard now.timeIntervalSince(created) >= minAge else { continue }
            try? fm.removeItem(at: entry)
        }
    }

    /// 暂存条目标识：只认可编码为 `support:lantransfer-outgoing/<UUID>/<文件名>` 的引用（绝对路径形式先规范化再判断）。
    private static func entryId(of ref: SourceRef) -> String? {
        let prefix = ContainerPaths.Root.applicationSupport.prefix + directoryName + "/"
        let encoded = ref.value.hasPrefix(prefix) ? ref.value : ContainerPaths.encode(ContainerPaths.resolve(ref.value))
        guard encoded.hasPrefix(prefix) else { return nil }
        let parts = encoded.dropFirst(prefix.count).split(separator: "/", omittingEmptySubsequences: false)
        guard parts.count == 2, !parts[1].isEmpty, UUID(uuidString: String(parts[0])) != nil else {
            return nil
        }
        return String(parts[0])
    }

    private static func sanitizedFileName(_ name: String) -> String {
        let last = (name as NSString).lastPathComponent
        if last.isEmpty || last == "." || last == ".." || last == "/" {
            return "file"
        }
        return last
    }

    private static func coordinatedCopy(from source: URL, to dst: URL) throws {
        var coordinationError: NSError?
        let copyFailure = CopyFailureBox()
        NSFileCoordinator(filePresenter: nil).coordinate(readingItemAt: source, options: [], error: &coordinationError) { readURL in
            do {
                try FileManager.default.copyItem(at: readURL, to: dst)
            } catch {
                copyFailure.error = error
            }
        }
        if let coordinationError {
            throw coordinationError
        }
        if let error = copyFailure.error {
            throw error
        }
    }
}

/// 在同步协调读取回调中带出复制错误（回调在调用线程上同步执行）。
private final class CopyFailureBox: @unchecked Sendable {
    var error: Error?
}

private final class FileHandleTempWriter: TempWriter, @unchecked Sendable {
    private let lock = NSLock()
    private let handle: FileHandle
    private var closed = false

    init(url: URL, offset: Int64) throws {
        let h = try FileHandle(forWritingTo: url)
        try h.truncate(atOffset: UInt64(max(offset, 0)))
        try h.seekToEnd()
        self.handle = h
    }

    deinit {
        closeSync()
    }

    func write(_ data: Data) async -> IoResult {
        lock.withLock {
            guard !closed else { return .failed(detail: "文件句柄已关闭") }
            do {
                try handle.write(contentsOf: data)
                return .ok
            } catch {
                return .failed(detail: error.localizedDescription)
            }
        }
    }

    func flushSync() async -> IoResult {
        lock.withLock {
            guard !closed else { return .ok }
            do {
                try handle.synchronize()
                return .ok
            } catch {
                return .failed(detail: error.localizedDescription)
            }
        }
    }

    func close() async {
        closeSync()
    }

    private func closeSync() {
        lock.withLock {
            guard !closed else { return }
            closed = true
            try? handle.close()
        }
    }
}

private final class FileHandleChunkReader: ChunkReader, @unchecked Sendable {
    private let lock = NSLock()
    private let handle: FileHandle
    private let scopedURL: URL?
    private var closed = false

    init(url: URL, offset: Int64, securityScoped: Bool) throws {
        let accessed = securityScoped ? url.startAccessingSecurityScopedResource() : false
        do {
            let h = try FileHandle(forReadingFrom: url)
            if offset > 0 {
                try h.seek(toOffset: UInt64(offset))
            }
            self.handle = h
            self.scopedURL = accessed ? url : nil
        } catch {
            if accessed { url.stopAccessingSecurityScopedResource() }
            throw error
        }
    }

    deinit {
        closeSync()
    }

    func read(maxBytes: Int) async -> Result<Data?, IoError> {
        lock.withLock {
            guard !closed else { return .success(nil) }
            do {
                if let data = try handle.read(upToCount: maxBytes), !data.isEmpty {
                    return .success(data)
                }
                return .success(nil)
            } catch {
                return .failure(IoError(error.localizedDescription))
            }
        }
    }

    func close() async {
        closeSync()
    }

    private func closeSync() {
        lock.withLock {
            guard !closed else { return }
            closed = true
            try? handle.close()
            scopedURL?.stopAccessingSecurityScopedResource()
        }
    }
}
