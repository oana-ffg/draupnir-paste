import CryptoKit
import Foundation
import Security

struct Problem: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

enum Storage {
    static func folder(_ root: URL, name: String) throws -> URL {
        var url = root.appending(path: name, directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true,
                                                 attributes: [.protectionKey: FileProtectionType.complete])
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try url.setResourceValues(values)
        return url
    }

    static let outbox = OutboxStore(directory: {
        guard let group = Bundle.main.object(forInfoDictionaryKey: "DraupnirGroup") as? String,
              let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: group)
        else { throw Problem("The Draupnir App Group is unavailable.") }
        return try folder(container, name: "Outbox")
    }, read: { try Secret.outbox.read() }, create: { try Secret.outbox.readOrCreateKey() })
}

struct OutboxKeyMissing: Error, Hashable {
    let files: Set<String>
}

struct OutboxStore: Sendable {
    let directory: @Sendable () throws -> URL
    let read: @Sendable () throws -> Data?
    let create: @Sendable () throws -> Data

    func open(initialize: Bool) throws -> Outbox {
        let directory = try directory()
        let key: Data
        if let existing = try read() {
            key = existing
        } else {
            guard initialize else { throw Problem("Open Draupnir to check sharing setup.") }
            // Only a positive Keychain "not found" reaches this branch.
            try Outbox.removeStalePartials(in: directory)
            let files = try encrypted(in: directory)
            guard files.isEmpty else { throw OutboxKeyMissing(files: files) }
            do { key = try create() }
            catch let error as NSError where error.domain == NSOSStatusErrorDomain
                && error.code == Int(errSecDuplicateItem) {
                guard let existing = try read() else {
                    throw Problem("The new sharing key could not be read. Check storage and retry.")
                }
                key = existing
            }
        }
        guard key.count == 32 else { throw Problem("Invalid encryption key. Data was preserved.") }
        let outbox = Outbox(directory: directory, key: SymmetricKey(data: key))
        if initialize { try outbox.ensureGeneration() }
        return outbox
    }

    private func encrypted(in folder: URL) throws -> Set<String> {
        Set(try FileManager.default.contentsOfDirectory(atPath: folder.path)
            .filter { $0.hasSuffix(".share") || $0.hasSuffix(".partial") })
    }

    /// The app has confirmed this exact snapshot. Never treat a locked key,
    /// a recovered key or a changed outbox as permission to discard files.
    func reset(_ confirmed: OutboxKeyMissing) throws {
        let folder = try directory()
        let manager = FileManager.default
        guard !confirmed.files.isEmpty, try encrypted(in: folder) == confirmed.files, try read() == nil else {
            throw Problem("Sharing setup changed. Check the queue again.")
        }
        let files = confirmed.files.map { folder.appending(path: $0) }
        try Outbox.validateFiles(files)
        try Outbox.rotateGeneration(in: folder)
        for url in files { try manager.removeItem(at: url) }
        _ = try open(initialize: true)
    }
}

struct KeychainReadError: Error {
    let status: OSStatus
    var cannotDecode: Bool { status == errSecDecode }
    var message: String { "Cannot read the Draupnir Keychain item (\(status))." }
}

enum Secret: String {
    case history, outbox, pairing

    func attributes(in info: [String: Any] = Bundle.main.infoDictionary ?? [:]) throws -> [String: Any] {
        var query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrAccount as String: rawValue,
            kSecAttrService as String: "com.firefungames.draupnir.ios.v1"
        ]
        let key = self == .outbox ? "DraupnirKeychain" : "DraupnirPrivateKeychain"
        guard let group = info[key] as? String, !group.isEmpty else { throw Problem("Missing Keychain access group.") }
        query[kSecAttrAccessGroup as String] = group
        return query
    }

    func read() throws -> Data? {
        var query = try attributes()
        query[kSecReturnData as String] = true
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        return try Self.readResult(status, item: item)
    }

    static func readResult(_ status: OSStatus, item: CFTypeRef?) throws -> Data? {
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess else { throw KeychainReadError(status: status) }
        guard let bytes = item as? Data else { throw Problem("Unexpected Draupnir Keychain item format.") }
        return bytes
    }

    func create(_ bytes: Data) throws {
        var query = try attributes()
        query[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        query[kSecValueData as String] = bytes
        let status = SecItemAdd(query as CFDictionary, nil)
        if self == .outbox && status == errSecDuplicateItem {
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(status))
        }
        guard status == errSecSuccess
        else { throw Problem("Cannot save the Draupnir Keychain item (\(status)).") }
    }

    func forget() throws {
        let status = SecItemDelete(try attributes() as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound
        else { throw Problem("Cannot remove the Draupnir Keychain item (\(status)).") }
    }

    func readOrCreateKey() throws -> Data {
        if let bytes = try read() {
            guard bytes.count == 32 else { throw Problem("Invalid encryption key. Data was preserved.") }
            return bytes
        }
        let bytes = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
        try create(bytes)
        return bytes
    }
}
