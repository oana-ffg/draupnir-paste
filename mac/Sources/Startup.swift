import CryptoKit
import Foundation
import LocalAuthentication

/// Opening history at launch (docs/bridge.md, "Opening history"). History
/// opens whenever its own key works: Keychain, Secure Enclave and vault
/// binding failures leave only the Sensitive Vault unavailable.
enum Startup {
    /// History exists, but its key is not in the Keychain.
    struct MissingHistoryKey: LocalizedError {
        var errorDescription: String? { "The key to this Mac’s clipboard history is missing from the Keychain." }
    }

    /// The Keychain items startup and sync read and write. The probe and tests
    /// use `MemoryKeychain`.
    struct KeyStore {
        var read: (Keychain.Account) throws -> String?
        var add: (Keychain.Account, String) throws -> Void
        var replace: (Keychain.Account, String) throws -> Void
        /// Removing an item that does not exist succeeds.
        var delete: (Keychain.Account) throws -> Void

        static let system = KeyStore(read: { account in
            guard account == .vaultPrivate else { return try Keychain.read(account) }
            let context = LAContext()
            context.localizedReason = "Finish setting up the Draupnir Sensitive Vault"
            return try Keychain.read(account, context: context)
        }, add: Keychain.add, replace: Keychain.replace, delete: Keychain.delete)
    }

    /// The Mac's Secure Enclave vault key: its stored representation and its
    /// ML-KEM-768 public key.
    struct EnclaveKey {
        let representation: Data
        let publicKey: Data
    }

    /// Prepares the enclave key at launch (creating it after the enrollment
    /// check when missing) and returns its public key. Nil without a Secure Enclave.
    typealias Prepare = (_ checkEnrollment: () throws -> Void) throws -> Data

    static var enclave: Prepare? {
        guard #available(macOS 26, *), SecureEnclave.isAvailable else { return nil }
        return VaultEnclave.prepare
    }

    enum VaultKey: Equatable {
        case key(String)
        /// Why the vault cannot be used.
        case unavailable(String)
    }

    /// The history key, and the vault's public key or why there is none.
    /// Interrupted first-run setup is resumed before the first open; keys of
    /// existing storage are never replaced.
    static func keys(databaseExists: Bool, store: KeyStore) throws -> (history: String, vault: VaultKey) {
        let stored = try store.read(.history)
        if databaseExists && stored == nil { throw MissingHistoryKey() }
        let vault: VaultKey
        do {
            vault = .key(try vaultKey(databaseExists: databaseExists, store: store))
        } catch {
            vault = .unavailable(error.localizedDescription)
        }
        if let stored { return (stored, vault) }
        var random = [UInt8](repeating: 0, count: 32)
        guard SecRandomCopyBytes(kSecRandomDefault, random.count, &random) == errSecSuccess else {
            throw Failure("Cannot generate a history key.")
        }
        let history = Data(random).base64EncodedString()
        try store.add(.history, history)
        return (history, vault)
    }

    private static func vaultKey(databaseExists: Bool, store: KeyStore) throws -> String {
        if let key = try store.read(.vaultPublic) { return key }
        guard !databaseExists else { throw Failure("The Sensitive Vault key is missing from the Keychain.") }
        let publicKey: String
        if let stored = try store.read(.vaultPrivate) {
            guard let bytes = Data(base64Encoded: stored) else { throw Failure("Unreadable vault key") }
            publicKey = try Curve25519.KeyAgreement.PrivateKey(rawRepresentation: bytes).publicKey.rawRepresentation
                .base64EncodedString()
        } else {
            let pair = try Core.call(["op": "keypair"])
            publicKey = try pair.required("publicKey")
            try store.add(.vaultPrivate, pair.required("privateKey"))
        }
        try store.add(.vaultPublic, publicKey)
        return publicKey
    }

    struct Opened {
        /// Why the Sensitive Vault is unavailable; nil when it is ready.
        let vaultReason: String?
        /// Problems the core reported while opening.
        let problems: [Problems.Problem]
    }

    static func database(in directory: URL) -> URL { directory.appending(path: "history.db") }

    /// Open history in the profile's directory, which the instance lock already holds.
    static func open(_ profile: Profile) throws -> Opened {
        let directory = profile.directory, preferences = profile.preferences, enclave = profile.enclave
        let db = database(in: directory)
        let exists = FileManager.default.fileExists(atPath: db.path)
        let (history, vault) = try keys(databaseExists: exists, store: profile.keys)
        var request: JSON = ["op": "open", "db": db.path, "key": history, "blobs": preferences.blobs(in: directory),
                             "archive": preferences.archive, "device": preferences.device]
        var reason: String?
        switch vault {
        case .unavailable(let why): reason = why
        case .key(let publicKey):
            do {
                // The vault opens with both keys or not at all, never weaker than it was bound.
                if let enclave {
                    request["vaultMLKEM768"] = try enclave {
                        if exists {
                            try Core.call(["op": "checkVaultEnrollment", "db": db.path, "key": history, "publicKey": publicKey])
                        }
                    }.base64EncodedString()
                }
                request["publicKey"] = publicKey
            } catch {
                reason = error.localizedDescription
            }
        }
        let opened = try Core.call(request)
        let ready = opened.string("vault") == "ready"
        return Opened(vaultReason: ready ? nil : reason ?? opened.string("vaultReason"), problems: Problems.parse(opened))
    }

    /// Rename the database and its SQLite side files to `<name>.moved-<stamp>`
    /// so a fresh history can start; nothing is deleted. Either everything
    /// moves or nothing does. Returns the moved database.
    static func moveAside(_ db: URL, stamp: String) throws -> URL {
        let moved = db.deletingLastPathComponent().appending(path: "\(db.lastPathComponent).moved-\(stamp)")
        let manager = FileManager.default
        var done: [(from: URL, to: URL)] = []
        do {
            // Side files first: a journal left behind would be applied to the new database.
            for suffix in ["-journal", "-wal", "-shm", ""] {
                let from = URL(fileURLWithPath: db.path + suffix), to = URL(fileURLWithPath: moved.path + suffix)
                guard suffix.isEmpty || manager.fileExists(atPath: from.path) else { continue }
                try manager.moveItem(at: from, to: to)
                done.append((from, to))
            }
        } catch {
            for (from, to) in done.reversed() { try manager.moveItem(at: to, to: from) }
            throw error
        }
        return moved
    }

    /// Replace the vault's keys and discard its entries. Authenticate first.
    /// The new enclave key is created before anything is replaced.
    static func resetVault(store: KeyStore, enclave: (() throws -> EnclaveKey)?) throws {
        let key = try enclave?()
        let pair = try Core.call(["op": "keypair"])
        let publicKey = try pair.required("publicKey")
        try store.replace(.vaultPrivate, pair.required("privateKey"))
        try store.replace(.vaultPublic, publicKey)
        var request: JSON = ["op": "vaultReset", "publicKey": publicKey]
        if let key {
            try store.replace(.vaultEnclave, key.representation.base64EncodedString())
            request["vaultMLKEM768"] = key.publicKey.base64EncodedString()
        }
        try Core.call(request)
    }
}
