import Foundation
import LanTransferDomain
import LanTransferEngine
import LanTransferProtocol
import Security
import UIKit

/// Keychain 本机身份存储：X25519 私钥仅存本机 Keychain（`AfterFirstUnlockThisDeviceOnly`，禁用 iCloud 同步），显示名存于设置中且在身份重置后保留。
public actor KeychainIdentityStore: IdentityStore {
    private static let service = "com.lantransfer.app.identity"
    private static let account = "device_identity_v1"
    /// 判定损坏后、覆盖前保留的原数据（只保留最近一份）。
    private static let backupAccount = "device_identity_v1.bak"
    private static let displayNameKey = "lan.deviceDisplayName"
    /// 用户在设置页保存过名称后不再自动改名。
    private static let displayNameUserSetKey = "lan.deviceDisplayNameUserSet"
    private static let blobSize = 16 + 32 + 32

    private let rng: any RngPort
    private let suiteName: String?

    public init(rng: any RngPort = SystemRng(), suiteName: String? = AppGroupConfig.groupId) {
        self.rng = rng
        self.suiteName = suiteName
    }

    private func defaults() -> UserDefaults {
        if let suiteName {
            return UserDefaults(suiteName: suiteName) ?? .standard
        }
        return .standard
    }

    private func savedDisplayName() -> String? {
        guard let saved = defaults().string(forKey: Self.displayNameKey), !saved.isEmpty else { return nil }
        return saved
    }

    public func displayName() async -> String {
        let (status, blob) = readKeychainBlob(account: Self.account)
        let deviceId = status == errSecSuccess ? blob.flatMap { decodeIdentity($0)?.deviceId } : nil
        return await resolveDisplayName(deviceId: deviceId)
    }

    public func setDisplayName(_ name: String) async -> StoreResult {
        let ud = defaults()
        ud.set(name, forKey: Self.displayNameKey)
        ud.set(true, forKey: Self.displayNameUserSetKey)
        return .ok
    }

    /// 生成或校正默认名称：iOS 16 起 `UIDevice.name` 通常只返回“iPhone”“iPad”等通用机型名，多台设备同名无法区分，
    /// 此时追加设备标识前 4 位十六进制（如 `iPhone-3F2A`）。旧版本自动保存的通用名称在用户未手动设置过时同样补上后缀；
    /// 名称只在确定后保存。
    private func resolveDisplayName(deviceId: DeviceId?) async -> String {
        let saved = savedDisplayName()
        if let saved, defaults().bool(forKey: Self.displayNameUserSetKey) {
            return saved
        }
        let (deviceName, model) = await MainActor.run { (UIDevice.current.name, UIDevice.current.model) }
        let genericNames: Set<String> = [DisplayNameRules.cleaned(model), DisplayNameRules.defaultIosName]
        if let saved, !genericNames.contains(saved) {
            return saved
        }
        let base = saved ?? DisplayNameRules.defaultName(modelOrComputerName: deviceName, type: .ios)
        guard genericNames.contains(base) else {
            defaults().set(base, forKey: Self.displayNameKey)
            return base
        }
        guard let deviceId else {
            return base
        }
        let named = "\(base)-\(deviceId.hexString.prefix(4).uppercased())"
        defaults().set(named, forKey: Self.displayNameKey)
        return named
    }

    public func loadOrCreate() async -> IdentityLoad {
        let (status, existingData) = readKeychainBlob(account: Self.account)

        if status == errSecSuccess, let blob = existingData {
            if let decoded = decodeIdentity(blob) {
                let name = await resolveDisplayName(deviceId: decoded.deviceId)
                return .loaded(DeviceIdentity(deviceId: decoded.deviceId, keyPair: decoded.keyPair, displayName: name))
            }
            // 已保存身份格式损坏：先备份原数据，再重新生成并覆盖保存，通知 UI 提示需重新配对
            _ = writeKeychainBlob(blob, account: Self.backupAccount)
            let fresh = await createFreshIdentity()
            if let err = writeKeychainBlob(encodeIdentity(fresh), account: Self.account) {
                return .saveFailed(detail: err, corrupted: true)
            }
            return .resetCorrupted(fresh)
        }

        if status == errSecItemNotFound {
            let fresh = await createFreshIdentity()
            if let err = writeKeychainBlob(encodeIdentity(fresh), account: Self.account) {
                return .saveFailed(detail: err, corrupted: false)
            }
            return .created(fresh)
        }

        // 暂时性错误（首次解锁前的 errSecInteractionNotAllowed、Keychain 暂不可用等）：不得重建身份，交由 UI 显示错误并重试
        return .saveFailed(detail: "Keychain OSStatus=\(status)", corrupted: false)
    }

    private func createFreshIdentity() async -> DeviceIdentity {
        let id = DeviceId(bytes: rng.nextBytes(count: 16))!
        let keyPair = X25519KeyPair.generate()
        let name = await resolveDisplayName(deviceId: id)
        return DeviceIdentity(deviceId: id, keyPair: keyPair, displayName: name)
    }

    private func encodeIdentity(_ id: DeviceIdentity) -> Data {
        var data = Data(capacity: Self.blobSize)
        data.append(id.deviceId.bytes)
        data.append(id.keyPair.privateKeyBytes())
        data.append(id.keyPair.publicKey)
        return data
    }

    private func decodeIdentity(_ data: Data) -> (deviceId: DeviceId, keyPair: X25519KeyPair)? {
        guard data.count == Self.blobSize else { return nil }
        let bytes = [UInt8](data)
        guard let deviceId = DeviceId(bytes: Data(bytes[0..<16])),
              let keyPair = try? X25519KeyPair.fromPrivateKey(Data(bytes[16..<48])) else {
            return nil
        }
        let storedPub = Data(bytes[48..<80])
        guard keyPair.publicKey == storedPub else { return nil }
        return (deviceId: deviceId, keyPair: keyPair)
    }

    private func readKeychainBlob(account: String) -> (OSStatus, Data?) {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: Self.service,
            kSecAttrAccount as String: account,
            kSecAttrSynchronizable as String: false,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        return (status, item as? Data)
    }

    /// 先 `SecItemUpdate`，条目不存在时再 `SecItemAdd`；不再“先删后加”，避免添加失败时连原有身份一起丢失。
    private func writeKeychainBlob(_ data: Data, account: String) -> String? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: Self.service,
            kSecAttrAccount as String: account,
            kSecAttrSynchronizable as String: false,
        ]
        let attributes: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        var status = SecItemUpdate(query as CFDictionary, attributes as CFDictionary)
        if status == errSecItemNotFound {
            var addQuery = query
            addQuery.merge(attributes) { _, new in new }
            status = SecItemAdd(addQuery as CFDictionary, nil)
        }
        return status == errSecSuccess ? nil : "Keychain OSStatus=\(status)"
    }
}
