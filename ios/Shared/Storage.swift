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

    static func outbox(initialize: Bool) throws -> Outbox {
        guard let group = Bundle.main.object(forInfoDictionaryKey: "DraupnirGroup") as? String,
              let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: group)
        else { throw Problem("The Draupnir App Group is unavailable.") }
        let directory = try folder(container, name: "Outbox")
        // A new key only while nothing is encrypted with the old one; the
        // pairing generation file is not encrypted.
        let encrypted = try FileManager.default.contentsOfDirectory(atPath: directory.path)
            .contains { $0.hasSuffix(".share") || $0.hasSuffix(".partial") }
        let key = try Secret.outbox.key(create: initialize && !encrypted)
        let outbox = Outbox(directory: directory, key: SymmetricKey(data: key))
        if initialize { try outbox.ensureGeneration() }
        return outbox
    }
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
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let bytes = item as? Data
        else { throw Problem("Cannot read the Draupnir Keychain item (\(status)).") }
        return bytes
    }

    func create(_ bytes: Data) throws {
        var query = try attributes()
        query[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        query[kSecValueData as String] = bytes
        let status = SecItemAdd(query as CFDictionary, nil)
        guard status == errSecSuccess
        else { throw Problem("Cannot save the Draupnir Keychain item (\(status)).") }
    }

    func forget() throws {
        let status = SecItemDelete(try attributes() as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound
        else { throw Problem("Cannot remove the Draupnir Keychain item (\(status)).") }
    }

    func key(create allowed: Bool) throws -> Data {
        if let bytes = try read() {
            guard bytes.count == 32 else { throw Problem("Invalid encryption key. Data was preserved.") }
            return bytes
        }
        guard allowed else { throw Problem("Key unavailable. Open Draupnir to set up or check storage.") }
        let bytes = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
        try create(bytes)
        return bytes
    }
}
