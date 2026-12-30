import CryptoKit
import Foundation
import LocalAuthentication

/// Opens history off the main thread, waiting while the Keychain is locked.
/// macOS can start login items behind a locked screen, as it does after an
/// update, and the history key is readable only while the Mac is unlocked.
/// Every other outcome goes to `finished`. Main thread only.
final class HistoryOpener {
    private let open: () throws -> Startup.Opened
    private let waiting: () -> Void
    private let finished: (Result<Startup.Opened, Error>) -> Void
    private enum State { case idle, opening, waiting }
    private var state = State.idle
    /// An unlock during an attempt that may have read the Keychain just before it.
    private var unlockedMeanwhile = false
    /// Tries again while waiting, because macOS may drop the unlock notification.
    private var fallback: Timer?
    private let interval: TimeInterval

    init(interval: TimeInterval = 30, open: @escaping () throws -> Startup.Opened, waiting: @escaping () -> Void,
         finished: @escaping (Result<Startup.Opened, Error>) -> Void) {
        self.interval = interval
        self.open = open
        self.waiting = waiting
        self.finished = finished
    }

    func start() {
        guard state != .opening else { return }
        state = .opening
        fallback?.invalidate()
        fallback = nil
        unlockedMeanwhile = false
        Core.background(open) { [weak self] in self?.attempted($0) }
    }

    /// The Mac may have been unlocked: try again if that is what history waits for.
    func unlocked() {
        switch state {
        case .idle: break
        case .opening: unlockedMeanwhile = true
        case .waiting: start()
        }
    }

    private func attempted(_ result: Result<Startup.Opened, Error>) {
        guard case .failure(let error as KeychainError) = result, error.locked else {
            state = .idle
            return finished(result)
        }
        state = .waiting
        if unlockedMeanwhile { return start() }
        let timer = Timer(timeInterval: interval, repeats: false) { [weak self] _ in self?.unlocked() }
        RunLoop.main.add(timer, forMode: .common)
        fallback = timer
        waiting()
    }
}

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
    /// enrollment check when missing), returns its public key and tags the
    /// exact stored representation. Nil without a Secure Enclave.
    typealias Prepare = (_ keys: KeyStore, _ account: Keychain.Account, _ checkEnrollment: () throws -> Void)
        throws -> (publicKey: Data, tag: String)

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
    /// existing storage are never replaced. A past mismatch only blocks
    /// a legacy private key whose tag still cannot be checked at launch.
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
        return .ready(try existing(slot, publicKey: publicKey, store: store, damaged: damaged))
    }

    private static func existing(_ slot: VaultSlot, publicKey: String, store: KeyStore, damaged: Set<String>) throws -> VaultKeys {
        let keys = VaultKeys(slot: slot, publicKey: publicKey)
        guard let found = try store.find(slot.privateKey) else { throw VaultKeyDamage(.missing, tag: keys.tag) }
        if let tag = found.tag {
            guard tag == keys.tag else { throw VaultKeyDamage(.mismatched, tag: keys.tag) }
        } else if damaged.contains(keys.tag) {
            throw VaultKeyDamage(.mismatched, tag: keys.tag)
        }
        return keys
    }

    /// Check a slot without creating or upgrading keys.
    private static func boundKeys(_ slot: VaultSlot, db: URL, history: String,
                                        profile: Profile, damaged: Set<String>) throws -> VaultKeys? {
        let store = profile.keys
        guard let original = try store.read(slot.publicKey) else { return nil }
        var query: JSON = ["op": "vaultBinding", "db": db.path, "key": history, "publicKey": original]
        let binding = try Core.call(query)
        if binding.string("binding") == "hybrid" {
            guard let prepare = profile.enclave, try store.find(slot.enclave) != nil else { return nil }
            let hardware = try prepare(store, slot.enclave) {
                throw Failure("Cannot enroll keys while resolving an interrupted vault reset.")
            }
            query["vaultMLKEM768"] = hardware.publicKey.base64EncodedString()
            guard try Core.call(query)["matches"] as? Bool == true else { return nil }
        } else if binding["matches"] as? Bool != true {
            return nil
        }
        return try existing(slot, publicKey: original, store: store, damaged: damaged)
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
        let fresh = try resumeMove(profile)
        let exists = FileManager.default.fileExists(atPath: db.path)
        let damaged = Set(preferences.strings(.vaultDamaged))
        let (history, vault) = try keys(databaseExists: exists, store: profile.keys, damaged: damaged)
        var request: JSON = ["op": "open", "db": db.path, "key": history, "blobs": fresh?.blobs ?? preferences.blobs(in: directory),
                             "archive": fresh?.archive ?? preferences.archive, "device": preferences.device]
        var reason: String?, chosen: VaultKeys?
        switch vault {
        case .unavailable(let why): reason = why
        case .ready(let candidate), .resuming(let candidate):
            do {
                var keys = candidate
                if case .resuming = vault, exists {
                    do {
                        keys = try boundKeys(candidate.slot.other, db: db, history: history,
                                             profile: profile, damaged: damaged) ?? candidate
                    } catch {
                        // An unreadable *retired* key must not hide a committed
                        // reset. Ignore its failure only on proof of the new pin.
                        guard let committed = try boundKeys(candidate.slot, db: db, history: history,
                                                            profile: profile, damaged: damaged) else { throw error }
                        keys = committed
                    }
                }
                // The vault opens with both keys or not at all, never weaker than it was bound.
                if let enclave {
                    let hardware = try enclave(profile.keys, keys.slot.enclave) {
                        if exists {
                            try Core.call(["op": "checkVaultEnrollment", "db": db.path, "key": history, "publicKey": keys.publicKey])
                        }
                    }
                    request["vaultMLKEM768"] = hardware.publicKey.base64EncodedString()
                    keys.enclaveTag = hardware.tag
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
        if ready, let chosen, damaged.contains(chosen.tag) {
            preferences.set(Array(damaged.subtracting([chosen.tag])).sorted(), .vaultDamaged)
        }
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

    /// One durable plan for the exact SQLite family at confirmation time.
    /// The completed record seeds the new database only. Once open, the core
    /// uses its committed paths, including any subsequent storage moves.
    private struct Move: Codable {
        static let family = ["-journal", "-wal", "-shm", ".spool", ""]
        let stamp: String
        let suffixes: [String]
        let images: UUID
        var done = false

        static func manifest(_ profile: Profile) -> URL { profile.directory.appending(path: "history-move.json") }

        static func exists(_ url: URL) throws -> Bool {
            var info = stat()
            guard lstat(url.path, &info) == 0 else {
                if errno == ENOENT { return false }
                throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
            }
            guard info.st_mode & S_IFMT == (url.pathExtension == "spool" ? S_IFDIR : S_IFREG) else { throw Failure("Unexpected file type in the history set.") }
            return true
        }

        static func flush(_ url: URL) throws {
            let fd = Darwin.open(url.path, O_RDONLY | O_NOFOLLOW)
            guard fd >= 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
            defer { close(fd) }
            guard fsync(fd) == 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        }

        func save(_ profile: Profile) throws {
            let file = Self.manifest(profile)
            try JSONEncoder().encode(self).write(to: file, options: .atomic)
            try Self.flush(file)
            try Self.flush(profile.directory)
        }

        func files(_ db: URL, _ suffix: String) throws -> (URL, URL) {
            guard !stamp.isEmpty, stamp.utf8.count <= 64,
                  stamp.utf8.allSatisfy({ (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0) || $0 == 45 })
            else { throw Failure("Invalid recovery timestamp.") }
            return (URL(fileURLWithPath: db.path + suffix), URL(fileURLWithPath: db.path + ".moved-" + stamp + suffix))
        }
    }

    /// The caller holds the instance lock. After the first rename we only roll
    /// forward, and a conflicting source or destination stops startup.
    static func moveAside(_ profile: Profile, stamp: String, afterRename: () throws -> Void = {}) throws -> URL {
        _ = try resumeMove(profile)
        let db = database(in: profile.directory)
        let suffixes = try Move.family.filter { try Move.exists(URL(fileURLWithPath: db.path + $0)) }
        guard suffixes.contains("") else { throw Failure("The original history is missing.") }
        let plan = Move(stamp: stamp, suffixes: suffixes, images: UUID())
        for suffix in Move.family {
            guard try !Move.exists(plan.files(db, suffix).1) else { throw Failure("A saved history already uses this name.") }
        }
        try plan.save(profile)
        _ = try resumeMove(profile, afterRename: afterRename)
        return try plan.files(db, "").1
    }

    static func resumeMove(_ profile: Profile, afterRename: () throws -> Void = {}) throws -> StorageLocations? {
        let file = Move.manifest(profile)
        guard try Move.exists(file) else { return nil }
        var plan = try JSONDecoder().decode(Move.self, from: Data(contentsOf: file))
        let seed = StorageLocations(blobs: profile.directory.appending(path: "Images-" + plan.images.uuidString).path, archive: "")
        guard !plan.done else { return seed }
        let db = database(in: profile.directory)
        guard plan.suffixes.contains(""), plan.suffixes == Move.family.filter({ plan.suffixes.contains($0) }) else {
            throw Failure("The history recovery record is inconsistent.")
        }
        try profile.keys.delete(.cloudEnabled)
        for suffix in Move.family {
            let (source, destination) = try plan.files(db, suffix)
            let from = try Move.exists(source), to = try Move.exists(destination)
            guard plan.suffixes.contains(suffix) ? from != to : !from && !to else {
                throw Failure("The history files changed during recovery. No database was opened.")
            }
            guard from else { continue }
            guard renamex_np(source.path, destination.path, UInt32(RENAME_EXCL)) == 0 else {
                throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
            }
            try afterRename()
        }
        try Move.flush(profile.directory)
        plan.done = true
        try plan.save(profile)
        return seed
    }

    /// A finished reset: the keys the vault now uses, and why the keys they
    /// replaced are still in the Keychain, if they are.
    struct Reset {
        let keys: VaultKeys
        let unfinished: String?
    }

    /// Keep the pinned slot until commit, even if an interrupted reset left
    /// the selector pointing elsewhere or the old enclave cannot be restored.
    static func slotToKeep(_ current: VaultSlot, db: URL, store: KeyStore) throws -> VaultSlot {
        guard let history = try store.read(.history) else { throw MissingHistoryKey() }
        func matches(_ slot: VaultSlot) throws -> Bool? {
            // A read error must abort the reset. Missing or noncanonical
            // public keys leave any remaining private material unidentified.
            var query: JSON = ["op": "vaultBinding", "db": db.path, "key": history]
            if let key = try store.read(slot.publicKey), let decoded = Data(base64Encoded: key),
               decoded.count == 32, decoded.base64EncodedString() == key {
                query["publicKey"] = key
            }
            let binding = try Core.call(query)
            if binding.string("binding") == "none" { return false }
            guard let matched = binding["classicalMatches"] as? Bool else {
                return try slot.exists(store) ? nil : false
            }
            // A nonmatching public item may itself have been replaced.
            // Only a matching tag ties a surviving private key to that item.
            if !matched, let item = try store.find(slot.privateKey),
               item.tag != VaultKeys.tag(query.string("publicKey")) { return nil }
            return matched
        }
        let first = try matches(current), second = try matches(current.other)
        // Each reset generates a fresh Curve25519 pair. One match identifies
        // the live slot. Otherwise reuse only an empty or proven stale slot.
        if second == false || (first == true && second == nil) { return current }
        if first == false || (second == true && first == nil) { return current.other }
        throw Failure("Cannot distinguish the two vault keys. Restore the original Keychain before resetting.")
    }

    /// Replace the vault's keys and discard its entries. Authenticate first.
    /// The new keys go into the slot not in use, complete, before the core
    /// switches to them; the old slot stays until it has (`VaultSlots`).
    /// A vault protected by the Secure Enclave is never reset without it.
    static func resetVault(db: URL, store: KeyStore, context: LAContext, enclave: (() throws -> EnclaveKey)?) throws -> Reset {
        let slots = try VaultSlots.read(store)
        if enclave == nil, try store.find(slots.current.enclave) != nil || store.find(slots.current.other.enclave) != nil {
            throw Failure("This Sensitive Vault has Secure Enclave keys. Try again when the Secure Enclave is available.")
        }
        let current = try slotToKeep(slots.current, db: db, store: store)
        let next = current.other
        var request: JSON = ["op": "vaultResetChallenge"]
        let recipient = try enclave?()
        if let key = recipient {
            request["vaultMLKEM768"] = key.publicKey.base64EncodedString()
        }
        let pair = try Core.call(["op": "keypair"])
        let keys = VaultKeys(slot: next, publicKey: try pair.required("publicKey"),
                             enclaveTag: recipient.map { KeyItem.tag(of: $0.representation.base64EncodedString()) })
        let challenge = try Core.call(request)
        var entry: SymmetricKey?
        if let recipient {
            guard let ciphertext = Data(base64Encoded: try challenge.required("encapsulation")), ciphertext.count == 1088
            else { throw Failure("Invalid Sensitive Vault reset challenge.") }
            entry = try recipient.decapsulate(ciphertext)
        }
        let id = try challenge.required("id")
        // Normalize the selector before reclaiming stale keys. Keep the
        // public identity readable across every partial write and cleanup.
        if slots != VaultSlots(current: current) { try VaultSlots(current: current).write(store) }
        try next.discard(store)
        var added: [Keychain.Account] = []
        var encoded = Data()
        defer { encoded.resetBytes(in: encoded.indices) }
        do {
            try store.add(next.publicKey, keys.publicKey, nil)
            added.append(next.publicKey)
            if let recipient {
                try store.add(next.enclave, recipient.representation.base64EncodedString(), nil)
                added.append(next.enclave)
            }
            try store.add(next.privateKey, pair.required("privateKey"), keys.tag)
            added.append(next.privateKey)
            _ = try keys.hardwareKey(store)
            encoded = try keys.privateKey(store, context: context)
            try VaultSlots(current: current, resetting: next).write(store)
        } catch let failure {
            // No reset has been submitted. Remove only items this attempt added.
            do { for account in added.reversed() { try store.delete(account) } }
            catch { throw Failure("\(failure.localizedDescription) Could not remove new keys. \(error.localizedDescription)") }
            throw failure
        }
        do {
            _ = try Core.unlock("vaultReset", id: id, encoded: encoded, entry: entry)
        } catch let refusal as CoreError where refusal.code == .invalid || refusal.code == .unauthorized {
            // These challenge refusals precede the database transaction. An
            // ambiguous failure must leave both slots for the next launch.
            do { try VaultSlots.finish(current, store) }
            catch { throw Failure("\(refusal.localizedDescription) Could not roll back the key record. \(error.localizedDescription)") }
            throw refusal
        }
        do {
            try VaultSlots.finish(next, store)
            return Reset(keys: keys, unfinished: nil)
        } catch {
            return Reset(keys: keys, unfinished: "The Sensitive Vault was reset, but its old keys could not be removed from "
                         + "the Keychain. Draupnir tries again at the next launch. \(error.localizedDescription)")
        }
    }
}
