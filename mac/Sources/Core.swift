import CryptoKit
import Foundation
import LocalAuthentication
import Security

typealias JSON = [String: Any]
struct Failure: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

/// A failure reported by the core. Branch on `code`; show `message` to people.
/// Codes mirror the table in docs/bridge.md. A code this build does not know
/// is treated as unclassified.
struct CoreError: LocalizedError {
    enum Code: String {
        case error, invalid, refused, expired, busy, offline, unauthorized
        case tooLarge = "too_large", notFound = "not_found", rateLimited = "rate_limited"
        case accountMismatch = "account_mismatch", invalidPairing = "invalid_pairing"
        case storageUnavailable = "storage_unavailable", vaultUnavailable = "vault_unavailable"
        case newerSchema = "newer_schema"
    }
    let code: Code
    let message: String
    var errorDescription: String? { message }

    init(_ code: Code, _ message: String) {
        self.code = code
        self.message = message
    }

    /// The failure in a core reply, or nil when the reply succeeded.
    init?(reply: JSON) {
        guard reply["ok"] as? Bool != true else { return nil }
        self.init(Code(rawValue: reply.string("code")) ?? .error,
                  reply["error"] as? String ?? "Core request failed")
    }
}

extension Error {
    /// The core's stable code, or nil for failures that did not come from the core.
    var coreCode: CoreError.Code? { (self as? CoreError)?.code }
}

extension Dictionary where Key == String, Value == Any {
    func string(_ key: String) -> String { self[key] as? String ?? "" }
    func required(_ key: String) throws -> String {
        let value = string(key)
        guard !value.isEmpty else { throw Failure("Missing response field \(key)") }
        return value
    }
    func item() throws -> JSON {
        guard let value = self["item"] as? JSON else { throw Failure("Missing item") }
        return value
    }
}

enum Keychain {
    enum Account: String { case history, vaultPrivate, vaultPublic, vaultEnclave, cloud, cloudEnabled }
    private static func query(_ account: Account) -> JSON {
        [kSecClass as String: kSecClassGenericPassword,
         kSecUseDataProtectionKeychain as String: true,
         kSecAttrService as String: "com.firefungames.draupnir",
         kSecAttrAccount as String: account.rawValue]
    }

    private static func check(_ status: OSStatus) throws {
        guard status == errSecSuccess else {
            let reason = SecCopyErrorMessageString(status, nil) as String? ?? String(status)
            throw Failure("Keychain • \(reason)")
        }
    }

    static func read(_ account: Account, context: LAContext? = nil) throws -> String? {
        guard let data = try readData(account, context: context) else { return nil }
        guard let value = String(data: data, encoding: .utf8), !value.isEmpty else { throw Failure("Unreadable Keychain item") }
        return value
    }

    static func readData(_ account: Account, context: LAContext? = nil) throws -> Data? {
        var request = query(account)
        request[kSecReturnData as String] = true
        if let context { request[kSecUseAuthenticationContext as String] = context }
        var result: CFTypeRef?
        let status = SecItemCopyMatching(request as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        try check(status)
        guard let data = result as? Data, !data.isEmpty else { throw Failure("Unreadable Keychain item") }
        return data
    }

    static func add(_ account: Account, _ value: String) throws {
        var request = query(account)
        request[kSecValueData as String] = Data(value.utf8)
        let protection = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        if account == .vaultPrivate {
            var error: Unmanaged<CFError>?
            guard let access = SecAccessControlCreateWithFlags(nil, protection, .userPresence, &error)
            else { throw Failure("Cannot enforce user presence for the Sensitive Vault.") }
            request[kSecAttrAccessControl as String] = access
        } else {
            request[kSecAttrAccessible as String] = protection
        }
        try check(SecItemAdd(request as CFDictionary, nil))
    }

    static func setCloudEnabled(_ enabled: Bool) throws {
        if enabled {
            try add(.cloudEnabled, "enabled")
        } else {
            try check(SecItemDelete(query(.cloudEnabled) as CFDictionary))
        }
    }

    static func forgetCloud() throws {
        try check(SecItemDelete(query(.cloud) as CFDictionary))
    }
}

enum Core {
    static let directory = URL.applicationSupportDirectory.appending(path: "Draupnir", directoryHint: .isDirectory)
    static var blobs: String { UserDefaults.standard.string(forKey: "blobs") ?? directory.appending(path: "Images").path }
    static var archive: String { UserDefaults.standard.string(forKey: "archive") ?? "" }
    static var device: String { UserDefaults.standard.string(forKey: "device") ?? "Mac" }
    private static let queue = DispatchQueue(label: "Draupnir.core", qos: .userInitiated)

    static func background<T>(_ work: @escaping () throws -> T, then: @escaping (Result<T, Error>) -> Void) {
        queue.async {
            let result = autoreleasepool { Result { try work() } }
            DispatchQueue.main.async { then(result) }
        }
    }

    private static func exchange(_ data: inout Data, agent: Bool) throws -> Data {
        defer { data.resetBytes(in: data.indices) }
        guard !data.contains(0) else { throw Failure("Invalid bridge message") }
        data.append(0)
        let result = data.withUnsafeBytes { bytes in
            let request = bytes.baseAddress!.assumingMemoryBound(to: CChar.self)
            return agent ? draupnir_agent(request) : draupnir_call(request)
        }
        return try takeReply(result)
    }

    private static func takeReply(_ result: UnsafeMutablePointer<CChar>?) throws -> Data {
        guard let reply = result else { throw Failure("Invalid bridge message") }
        defer { draupnir_free(reply) }
        return Data(bytes: reply, count: strlen(reply))
    }

    static func agent(_ data: Data) -> Data {
        var request = data
        do { return try exchange(&request, agent: true) }
        catch { return Data(#"{"ok":false,"error":"Invalid IPC message","code":"invalid"}"#.utf8) }
    }

    @discardableResult
    static func call(_ request: JSON) throws -> JSON {
        var data = try JSONSerialization.data(withJSONObject: request)
        var reply = try exchange(&data, agent: false)
        return try parse(&reply)
    }

    private static func parse(_ reply: inout Data) throws -> JSON {
        defer { reply.resetBytes(in: reply.indices) }
        guard let response = try JSONSerialization.jsonObject(with: reply) as? JSON else {
            throw Failure("Invalid core response")
        }
        if let failure = CoreError(reply: response) { throw failure }
        return response
    }

    static func open() throws {
        let manager = FileManager.default
        let db = directory.appending(path: "history.db")
        try manager.createDirectory(at: directory, withIntermediateDirectories: true,
                                    attributes: [.posixPermissions: 0o700])
        try manager.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory.path)
        let (key, publicKey) = try startupKeys(databaseExists: manager.fileExists(atPath: db.path),
            read: { account in
                guard account == .vaultPrivate else { return try Keychain.read(account) }
                let context = LAContext()
                context.localizedReason = "Finish setting up the Draupnir Sensitive Vault"
                return try Keychain.read(account, context: context)
            }, add: Keychain.add)
        var request: JSON = ["op": "open", "db": db.path, "key": key, "publicKey": publicKey,
                             "blobs": blobs, "archive": archive, "device": device]
        if #available(macOS 26, *), SecureEnclave.isAvailable {
            let recipient = try VaultEnclave.prepare {
                if manager.fileExists(atPath: db.path) {
                    try call(["op": "checkVaultEnrollment", "db": db.path, "key": key, "publicKey": publicKey])
                }
            }
            request["vaultMLKEM768"] = recipient.base64EncodedString()
        }
        try call(request)
    }

    // Keychain writes are independent. Resume interrupted setup before the
    // first database open, without ever replacing keys for existing storage.
    static func startupKeys(databaseExists: Bool, read: (Keychain.Account) throws -> String?,
                            add: (Keychain.Account, String) throws -> Void) throws -> (String, String) {
        let history = try read(.history)
        let vault = try read(.vaultPublic)
        if let history, let vault { return (history, vault) }
        guard !databaseExists, history == nil else {
            throw Failure("Missing keys for existing storage. Restore the original Keychain before opening Draupnir.")
        }
        let publicKey: String
        if let vault {
            publicKey = vault
        } else {
            if let stored = try read(.vaultPrivate) {
                guard let bytes = Data(base64Encoded: stored) else { throw Failure("Unreadable vault key") }
                let secret = try Curve25519.KeyAgreement.PrivateKey(rawRepresentation: bytes)
                publicKey = secret.publicKey.rawRepresentation.base64EncodedString()
            } else {
                let pair = try call(["op": "keypair"])
                publicKey = try pair.required("publicKey")
                try add(.vaultPrivate, pair.required("privateKey"))
            }
            try add(.vaultPublic, publicKey)
        }
        var random = [UInt8](repeating: 0, count: 32)
        guard SecRandomCopyBytes(kSecRandomDefault, random.count, &random) == errSecSuccess else {
            throw Failure("Cannot generate a history key.")
        }
        let key = Data(random).base64EncodedString()
        try add(.history, key)
        return (key, publicKey)
    }

    static func vault(_ operation: String, id: String = "", context: LAContext) throws -> JSON {
        guard var encoded = try Keychain.readData(.vaultPrivate, context: context) else {
            throw Failure("Vault key unavailable. Restore the original Keychain.")
        }
        defer { encoded.resetBytes(in: encoded.indices) }
        var entry: SymmetricKey?
        if operation != "vault",
           let challenge = try call(["op": "vaultChallenge", "id": id])["encapsulation"] as? String {
            guard #available(macOS 26, *), let bytes = Data(base64Encoded: challenge) else {
                throw Failure("Cannot open this device-bound vault entry.")
            }
            entry = try VaultEnclave.restore(context).decapsulate(bytes)
        }
        return try unlock(operation, id: id, encoded: encoded, entry: entry)
    }

    static func unlock(_ operation: String, id: String, encoded: Data, entry: SymmetricKey?) throws -> JSON {
        guard var secret = Data(base64Encoded: encoded), secret.count == 32,
              entry == nil || entry?.bitCount == 256, !id.utf8.contains(0) else {
            throw Failure("Invalid vault input.")
        }
        defer { secret.resetBytes(in: secret.indices) }
        let result = secret.withUnsafeBytes { bytes in
            let key = bytes.bindMemory(to: UInt8.self).baseAddress!
            if let entry {
                return entry.withUnsafeBytes { draupnir_vault(operation, id, key, $0.bindMemory(to: UInt8.self).baseAddress!) }
            }
            return draupnir_vault(operation, id, key, nil)
        }
        var reply = try takeReply(result)
        return try parse(&reply)
    }
}
