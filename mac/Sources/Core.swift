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
        case error, invalid, stale, refused, expired, busy, offline, unauthorized
        case tooLarge = "too_large", notFound = "not_found", rateLimited = "rate_limited"
        case accountMismatch = "account_mismatch", invalidPairing = "invalid_pairing"
        case storageUnavailable = "storage_unavailable", vaultUnavailable = "vault_unavailable"
        case newerSchema = "newer_schema"
        case updateRequired = "update_required", workerOutdated = "worker_outdated"
        case accountKeyMismatch = "account_key_mismatch", accountUnverified = "account_unverified"
    }
    let days: Int?
    let code: Code
    let message: String
    var errorDescription: String? {
        switch code {
        case .updateRequired: "The relay requires a newer Draupnir. Update this app to continue syncing."
        case .workerOutdated: "This relay uses an older sync protocol. Update its Worker before syncing."
        case .accountKeyMismatch: "This device’s encryption key differs from the account’s. Pair again from a working device."
        case .accountUnverified: "The relay has no account key check yet. Sync an already paired device, then try again."
        default: message
        }
    }

    init(_ code: Code, _ message: String, days: Int? = nil) {
        self.days = days
        self.code = code
        self.message = message
    }

    /// The failure in a core reply, or nil when the reply succeeded.
    init?(reply: JSON) {
        guard reply["ok"] as? Bool != true else { return nil }
        self.init(Code(rawValue: reply.string("code")) ?? .error,
                  reply["error"] as? String ?? "Core request failed", days: reply["days"] as? Int)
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

enum Core {
    private static let queue = DispatchQueue(label: "Draupnir.core", qos: .userInitiated)

    static func background<T>(_ work: @escaping () throws -> T, then: @escaping (Result<T, Error>) -> Void) {
        enqueue {
            let result = Result { try work() }
            DispatchQueue.main.async { then(result) }
        }
    }

    /// Run `work` on the core's queue, after everything queued before it.
    static func enqueue(_ work: @escaping () -> Void) {
        queue.async { autoreleasepool(invoking: work) }
    }

    /// Wait until everything queued so far has run.
    static func drain() { queue.sync {} }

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

    /// A vault operation with the keys history opened with (nil when the
    /// vault is unavailable), after the user authenticated with `context`.
    static func vault(_ operation: String, id: String = "", keys: KeyStore, vault: VaultKeys?, context: LAContext) throws -> JSON {
        guard let vault else { throw CoreError(.vaultUnavailable, "The Sensitive Vault is unavailable.") }
        var encoded: Data
        do {
            encoded = try vault.privateKey(keys, context: context)
        } catch let damage as VaultKeyDamage {
            // Disable deposits on this queue, even if the drawer has gone away.
            let slots: VaultSlots
            do { slots = try VaultSlots.read(keys) }
            catch {
                try call(["op": "vaultDisable"])
                throw damage
            }
            if slots.current != vault.slot && slots.resetting != vault.slot {
                throw CoreError(.stale, "The Sensitive Vault was reset.")
            }
            try call(["op": "vaultDisable"])
            throw damage
        }
        defer { encoded.resetBytes(in: encoded.indices) }
        var entry: SymmetricKey?
        if operation != "vault",
           let challenge = try call(["op": "vaultChallenge", "id": id])["encapsulation"] as? String {
            guard #available(macOS 26, *), let bytes = Data(base64Encoded: challenge) else {
                throw Failure("Cannot open this device-bound vault entry.")
            }
            entry = try VaultEnclave.restore(keys, vault.slot.enclave, context: context).decapsulate(bytes)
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
