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

    /// The Mac's Secure Enclave vault key: its stored representation and its
    /// ML-KEM-768 public key.
    struct EnclaveKey {
        let representation: Data
        let publicKey: Data
        let decapsulate: (Data) throws -> SymmetricKey
    }

    /// Prepares the slot's enclave key at launch (creating it after the
    /// enrollment check when missing) and returns its public key. Nil without a Secure Enclave.
    typealias Prepare = (_ keys: KeyStore, _ account: Keychain.Account, _ checkEnrollment: () throws -> Void) throws -> Data

    static var enclave: Prepare? {
        guard #available(macOS 26, *), SecureEnclave.isAvailable else { return nil }
        return VaultEnclave.prepare
    }

    enum VaultKey: Equatable {
        case ready(VaultKeys)
        /// A reset was interrupted after writing these keys; the core may already use them.
        case resuming(VaultKeys)
        /// Why the vault cannot be used.
        case unavailable(String)
    }

    /// The history key, and the vault's keys or why there are none.
    /// Interrupted first-run setup is resumed before the first open; keys of
    /// existing storage are never replaced. `damaged` holds the tags of
    /// public keys whose private key was found missing or wrong while in use.
    static func keys(databaseExists: Bool, store: KeyStore, damaged: Set<String> = []) throws -> (history: String, vault: VaultKey) {
        let stored = try store.read(.history)
        if databaseExists && stored == nil { throw MissingHistoryKey() }
        let vault: VaultKey
        do {
            vault = try vaultKey(databaseExists: databaseExists, store: store, damaged: damaged)
        } catch {
            vault = .unavailable(error.localizedDescription)
        }
        if let stored { return (stored, vault) }
        var random = [UInt8](repeating: 0, count: 32)
        guard SecRandomCopyBytes(kSecRandomDefault, random.count, &random) == errSecSuccess else {
            throw Failure("Cannot generate a history key.")
        }
        let history = Data(random).base64EncodedString()
        try store.add(.history, history, nil)
        return (history, vault)
    }

    /// The private key's presence and its pairing with the public key are
    /// checked without reading it, so launch never asks for authentication.
    private static func vaultKey(databaseExists: Bool, store: KeyStore, damaged: Set<String>) throws -> VaultKey {
        let slots = try VaultSlots.read(store)
        if let next = slots.resetting {
            if let publicKey = try store.read(next.publicKey), try store.find(next.privateKey)?.tag == VaultKeys.tag(publicKey) {
                let keys = VaultKeys(slot: next, publicKey: publicKey)
                guard !damaged.contains(keys.tag) else { throw VaultKeyDamage(.mismatched, tag: keys.tag) }
                return .resuming(keys)
            }
            // A key can also disappear *after* the switch. Try the old slot,
            // but discard nothing until the core confirms its binding.
        }
        let slot = slots.current
        guard let publicKey = try store.read(slot.publicKey) else {
            guard !databaseExists else { throw Failure("The Sensitive Vault key is missing from the Keychain.") }
            return .ready(try createVaultKeys(slot, store: store))
        }
        let keys = VaultKeys(slot: slot, publicKey: publicKey)
        guard let found = try store.find(slot.privateKey) else { throw VaultKeyDamage(.missing, tag: keys.tag) }
        if (found.tag != nil && found.tag != keys.tag) || damaged.contains(keys.tag) {
            throw VaultKeyDamage(.mismatched, tag: keys.tag)
        }
        return .ready(keys)
    }

    /// First run: a new key pair, or the public half of a private key an
    /// interrupted first run already stored.
    private static func createVaultKeys(_ slot: VaultSlot, store: KeyStore) throws -> VaultKeys {
        let publicKey: String
        let context = LAContext()
        context.localizedReason = "Finish setting up the Draupnir Sensitive Vault"
        if let stored = try store.read(slot.privateKey, context: context) {
            guard let bytes = Data(base64Encoded: stored) else { throw Failure("Unreadable vault key") }
            publicKey = try Curve25519.KeyAgreement.PrivateKey(rawRepresentation: bytes).publicKey.rawRepresentation
                .base64EncodedString()
        } else {
            let pair = try Core.call(["op": "keypair"])
            publicKey = try pair.required("publicKey")
            try store.add(slot.privateKey, pair.required("privateKey"), VaultKeys.tag(publicKey))
        }
        try store.add(slot.publicKey, publicKey, nil)
        return VaultKeys(slot: slot, publicKey: publicKey)
    }

    struct Opened {
        /// The keys the vault is bound to; nil when it is unavailable.
        let vault: VaultKeys?
        /// Why the Sensitive Vault is unavailable; nil when it is ready.
        let vaultReason: String?
        /// Problems the core reported while opening, and an unfinished reset's cleanup.
        let problems: [Problems.Problem]
    }

    static func database(in directory: URL) -> URL { directory.appending(path: "history.db") }

    /// Open history in the profile's directory, which the instance lock already holds.
    static func open(_ profile: Profile) throws -> Opened {
        let directory = profile.directory, preferences = profile.preferences, enclave = profile.enclave
        let db = database(in: directory)
        let exists = FileManager.default.fileExists(atPath: db.path)
        let (history, vault) = try keys(databaseExists: exists, store: profile.keys,
                                        damaged: Set(preferences.strings(.vaultDamaged)))
        var request: JSON = ["op": "open", "db": db.path, "key": history, "blobs": preferences.blobs(in: directory),
                             "archive": preferences.archive, "device": preferences.device]
        var reason: String?, chosen: VaultKeys?
        switch vault {
        case .unavailable(let why): reason = why
        case .ready(let keys), .resuming(let keys):
            do {
                // The vault opens with both keys or not at all, never weaker than it was bound.
                if let enclave {
                    request["vaultMLKEM768"] = try enclave(profile.keys, keys.slot.enclave) {
                        if exists {
                            try Core.call(["op": "checkVaultEnrollment", "db": db.path, "key": history, "publicKey": keys.publicKey])
                        }
                    }.base64EncodedString()
                }
                request["publicKey"] = keys.publicKey
                chosen = keys
            } catch {
                reason = error.localizedDescription
            }
        }
        let opened = try Core.call(request)
        let ready = opened.string("vault") == "ready"
        var problems = Problems.parse(opened)
        reason = ready ? nil : reason ?? opened.string("vaultReason")
        if ready, let chosen, exists {
            // The core verified the binding. Retry even after a crash between
            // selecting the new slot and removing the keys it replaced.
            do {
                let slots = try VaultSlots.read(profile.keys)
                if slots.resetting != nil {
                    try VaultSlots.finish(chosen.slot, profile.keys)
                } else if try chosen.slot.other.exists(profile.keys) {
                    try chosen.slot.other.discard(profile.keys)
                }
            } catch {
                problems.append(.init(code: "error", message: "Could not finish Sensitive Vault key cleanup. "
                                      + "Draupnir tries again at the next launch. \(error.localizedDescription)"))
            }
        } else if case .resuming = vault {
            reason = "Resetting the Sensitive Vault did not finish. \(reason ?? "")"
        }
        return Opened(vault: ready ? chosen : nil, vaultReason: reason, problems: problems)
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

    /// A finished reset: the keys the vault now uses, and why the keys they
    /// replaced are still in the Keychain, if they are.
    struct Reset {
        let keys: VaultKeys
        let unfinished: String?
    }

    /// Replace the vault's keys and discard its entries. Authenticate first.
    /// The new keys go into the slot not in use, complete, before the core
    /// switches to them; the old slot stays until it has (`VaultSlots`).
    /// A vault protected by the Secure Enclave is never reset without it.
    static func resetVault(store: KeyStore, context: LAContext, enclave: (() throws -> EnclaveKey)?,
                           active: VaultKeys? = nil) throws -> Reset {
        var slots = try VaultSlots.read(store)
        if let active, slots.current != active.slot {
            guard slots.resetting == active.slot, try store.read(active.slot.publicKey) == active.publicKey else {
                throw Failure("Vault keys changed. Reopen Draupnir before resetting.")
            }
            try VaultSlots.finish(active.slot, store)
            slots = VaultSlots(current: active.slot)
        }
        if enclave == nil, try store.find(slots.current.enclave) != nil {
            throw Failure("This Sensitive Vault is protected by the Secure Enclave, which is unavailable right now. Try again later.")
        }
        let next = slots.current.other
        try next.discard(store)
        var request: JSON = ["op": "vaultResetChallenge"]
        let recipient = try enclave?()
        if let key = recipient {
            try store.add(next.enclave, key.representation.base64EncodedString(), nil)
            request["vaultMLKEM768"] = key.publicKey.base64EncodedString()
        }
        let pair = try Core.call(["op": "keypair"])
        let keys = VaultKeys(slot: next, publicKey: try pair.required("publicKey"))
        try store.add(next.privateKey, pair.required("privateKey"), keys.tag)
        try store.add(next.publicKey, keys.publicKey, nil)
        let challenge = try Core.call(request)
        var entry: SymmetricKey?
        if let recipient {
            guard let ciphertext = Data(base64Encoded: try challenge.required("encapsulation")), ciphertext.count == 1088
            else { throw Failure("Invalid Sensitive Vault reset challenge.") }
            entry = try recipient.decapsulate(ciphertext)
        }
        // Prove possession of the saved private key with the same authenticated context.
        var encoded = try keys.privateKey(store, context: context)
        defer { encoded.resetBytes(in: encoded.indices) }
        try VaultSlots(current: slots.current, resetting: next).write(store)
        // On failure the record still names the new slot: the next launch
        // opens with it if the core switched after all, and otherwise says
        // the reset did not finish.
        _ = try Core.unlock("vaultReset", id: challenge.required("id"), encoded: encoded, entry: entry)
        do {
            try VaultSlots.finish(next, store)
            return Reset(keys: keys, unfinished: nil)
        } catch {
            return Reset(keys: keys, unfinished: "The Sensitive Vault was reset, but its old keys could not be removed from "
                         + "the Keychain. Draupnir tries again at the next launch. \(error.localizedDescription)")
        }
    }
}
