import AppKit
import CryptoKit
import LocalAuthentication

/// Synthetic text the core classifies as a secret.
private let syntheticSecret = "AKIA" + String(repeating: "Q", count: 16)

/// Which vault keys launch accepts, without opening history: a private key
/// that is missing, tagged for another public key or found wrong in use
/// leaves the vault unavailable; a reset's slot is resumed or discarded.
func verifyVaultKeyChecks(_ pair: JSON) throws {
    let publicKey = try pair.required("publicKey"), privateKey = try pair.required("privateKey")
    func keychain(_ setup: (FakeKeychain) -> Void) -> FakeKeychain {
        let keychain = FakeKeychain()
        keychain.items[.history] = Data(repeating: 7, count: 32).base64EncodedString()
        keychain.items[.vaultPublic] = publicKey
        keychain.items[.vaultPrivate] = privateKey
        setup(keychain)
        return keychain
    }
    func vault(_ keychain: FakeKeychain, damaged: Set<String> = []) throws -> Startup.VaultKey {
        try Startup.keys(databaseExists: true, store: keychain.store, damaged: damaged).vault
    }
    func unavailable(_ vault: Startup.VaultKey) -> String? {
        if case .unavailable(let reason) = vault { return reason }
        return nil
    }
    let ready = Startup.VaultKey.ready(VaultKeys(slot: .a, publicKey: publicKey))
    // Keys from before tags existed are accepted; they are checked when used.
    try expect(try vault(keychain { _ in }) == ready)
    let restored = keychain { $0.tags[.vaultPrivate] = VaultKeys.tag(publicKey) }
    try expect(try vault(restored) == ready)
    try expect(try vault(restored, damaged: [VaultKeys.tag(publicKey)]) == ready)
    let missing = try vault(keychain { $0.items[.vaultPrivate] = nil })
    try expect(unavailable(missing) == VaultKeyDamage(.missing, tag: "").localizedDescription)
    let mismatched = VaultKeyDamage(.mismatched, tag: "").localizedDescription
    try expect(unavailable(try vault(keychain { $0.tags[.vaultPrivate] = VaultKeys.tag("another key") })) == mismatched)
    try expect(unavailable(try vault(keychain { _ in }, damaged: [VaultKeys.tag(publicKey)])) == mismatched)
    try expect(unavailable(try vault(keychain { $0.items[.vaultSlots] = "a>a" })) != nil)

    // The marker alone cannot prove that the core did not commit before key damage.
    let incomplete = keychain {
        $0.items[.vaultSlots] = "a>b"
        $0.items[.vaultPrivateB] = privateKey
        $0.tags[.vaultPrivateB] = VaultKeys.tag(publicKey)
    }
    try expect(try vault(incomplete) == ready && incomplete.items[.vaultSlots] == "a>b" && incomplete.items[.vaultPrivateB] != nil)
    // A complete one may already be in use by the core: launch tries it first.
    let complete = keychain {
        $0.items[.vaultSlots] = "a>b"
        $0.items[.vaultPrivateB] = privateKey
        $0.items[.vaultPublicB] = publicKey
        $0.tags[.vaultPrivateB] = VaultKeys.tag(publicKey)
    }
    try expect(try vault(complete) == .resuming(VaultKeys(slot: .b, publicKey: publicKey)) && complete.items[.vaultSlots] == "a>b")

    try expect(try vault(complete, damaged: [VaultKeys.tag(publicKey)]) == .resuming(VaultKeys(slot: .b, publicKey: publicKey)))
    try expect(complete.items[.vaultSlots] == "a>b" && complete.items[.vaultPrivateB] != nil)

    // In use, the private key must be there and belong to the public key.
    let keys = VaultKeys(slot: .a, publicKey: publicKey)
    try expect(try keys.privateKey(keychain { _ in }.store, context: LAContext()) == Data(privateKey.utf8))
    let other = try Core.call(["op": "keypair"]).required("privateKey")
    try expect(failure { try keys.privateKey(keychain { $0.items[.vaultPrivate] = other }.store, context: LAContext()) }
               as? VaultKeyDamage == VaultKeyDamage(.mismatched, tag: keys.tag))
    try expect(failure { try keys.privateKey(keychain { $0.items[.vaultPrivate] = nil }.store, context: LAContext()) }
               as? VaultKeyDamage == VaultKeyDamage(.missing, tag: keys.tag))
}

/// Startups that need a core of their own. History opens once per process,
/// so each scenario runs in a new process of this test program.
func verifyIsolatedStartups(_ workspace: URL) throws {
    let root = workspace.appending(path: "startups")
    func run(_ scenario: String, in name: String) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: CommandLine.arguments[0])
        process.arguments = [root.appending(path: name).path, scenario]
        try process.run()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { throw Failure("Startup scenario \(scenario) failed") }
    }
    let files = FileManager.default
    try files.createDirectory(at: root, withIntermediateDirectories: true)
    try run("missingPrivateKey", in: "missing")
    try run("damagedWhileRunning", in: "runtime")
    if #available(macOS 26, *) { try run("runtimeEnclave", in: "hybrid") }
    if #available(macOS 26, *) {
        try run("seedHybrid", in: "hybridPending")
        try files.copyItem(at: root.appending(path: "hybridPending"), to: root.appending(path: "migrated"))
        try run("migratedHybrid", in: "migrated")
        try run("unfinishedHybrid", in: "hybridPending")
    }
    if #available(macOS 26, *) {
        try run("commitHybrid", in: "committedHybrid")
        try run("preserveHybrid", in: "committedHybrid")
    }
    try run("archiveLifecycle", in: "archiving")
    try run("noncanonicalReset", in: "noncanonical")
    try run("seed", in: "seed")
    for name in ["incomplete", "unfinished", "committed", "aborted"] {
        try files.copyItem(at: root.appending(path: "seed"), to: root.appending(path: name))
    }
    try run("restoredKey", in: "seed")
    try run("incompleteReset", in: "incomplete")
    try run("unfinishedReset", in: "unfinished")
    try run("abortedReset", in: "aborted")
    try run("committedReset", in: "committed")
    try files.copyItem(at: root.appending(path: "committed"), to: root.appending(path: "stale"))
    try run("staleReset", in: "stale")
    try files.copyItem(at: root.appending(path: "committed"), to: root.appending(path: "mixed"))
    try run("mixedReset", in: "mixed")
    try files.copyItem(at: root.appending(path: "committed"), to: root.appending(path: "damaged"))
    try run("damagedReset", in: "damaged")
    try run("resumeCommittedReset", in: "committed")
}

func runStartupScenario(_ scenario: String, _ directory: URL) throws {
    _ = NSApplication.shared
    let db = Startup.database(in: directory)
    let saved = directory.appending(path: "keychain.json")
    let keychain = FileManager.default.fileExists(atPath: saved.path) ? try FakeKeychain.load(saved) : FakeKeychain()
    let lock = try InstanceLock(directory: directory)
    defer { withExtendedLifetime(lock) {} }
    func open() throws -> Startup.Opened { try Startup.open(testProfile(directory, keychain: keychain)) }
    func secretClass() throws -> String {
        try Core.call(["op": "capture", "kind": "text", "text": syntheticSecret, "source": "Test"]).string("class")
    }
    /// The vault works with the keys history opened with.
    func usable(_ keys: VaultKeys) throws {
        let id = try Core.call(["op": "generate", "length": 16]).required("id")
        let encoded = try keys.privateKey(keychain.store, context: LAContext())
        var entry: SymmetricKey?
        if let hardware = try keys.hardwareKey(keychain.store) {
            guard #available(macOS 26, *), let bytes = Data(base64Encoded: hardware),
                  let challenge = try Data(base64Encoded: Core.call(["op": "vaultChallenge", "id": id]).required("encapsulation"))
            else { throw Failure("Invalid test recipient or challenge") }
            entry = try MLKEM768.PrivateKey(integrityCheckedRepresentation: bytes).decapsulate(challenge)
        }
        try expect(try Core.unlock("reveal", id: id, encoded: encoded, entry: entry).item().string("text").count == 16)
    }
    // Fail during preparation and at the final pre-commit write. Only stale keys can change.
    func recover(_ live: VaultSlot, enclave: (() throws -> Startup.EnclaveKey)? = nil) throws {
        let before = keychain.items
        for account in [live.publicKey, live.other.publicKey] {
            keychain.unreadable = [account]
            try expect(failure { try Startup.resetVault(db: db, store: keychain.store, context: LAContext(), enclave: enclave) } != nil)
            try expect(before == keychain.items)
        }
        keychain.unreadable = []
        // The selector alone can name the wrong slot. A partial write or
        // removal must still let the next reset identify the safe one.
        var observed = keychain.store
        var keep = live
        func checkpoint() throws {
            let slots = try VaultSlots.read(keychain.store)
            try expect(try Startup.slotToKeep(slots.current, db: db, store: keychain.store) == keep)
        }
        let (add, set, delete) = (observed.add, observed.set, observed.delete)
        observed.add = { account, value, tag in
            try add(account, value, tag)
            try checkpoint()
        }
        observed.delete = { account in
            try delete(account)
            try checkpoint()
        }
        observed.set = { account, value in
            try set(account, value)
            if account == .vaultSlots && value == live.other.rawValue { keep = live.other }
            try checkpoint()
        }
        var blocked = observed
        var attempted = false
        blocked.set = { account, value in
            if account == .vaultSlots && value.contains(">") {
                attempted = true
                throw Failure("Simulated interruption before commit")
            }
            try observed.set(account, value)
        }
        try expect(failure { try Startup.resetVault(db: db, store: blocked, context: LAContext(), enclave: enclave) } != nil)
        try expect(attempted)
        for account in [live.publicKey, live.privateKey, live.enclave] {
            try expect(keychain.items[account] == before[account])
        }
        let reset = try Startup.resetVault(db: db, store: observed, context: LAContext(), enclave: enclave)
        try expect(reset.keys.slot == live.other && reset.unfinished == nil && keep == live.other)
        try expect(try !live.exists(keychain.store))
        try usable(reset.keys)
    }
    switch scenario {
    case "archiveLifecycle":
        _ = try open()
        let root = directory.appending(path: "archive")
        let current = try StorageLocations.read()
        let configured = StorageLocations(blobs: current.blobs, archive: root.path)
        try expect(try configured.apply(replacing: current).isEmpty)
        let ids = try (1...3).map { number in
            try Core.call(["op": "capture", "kind": "text", "text": "Archive fixture \(number)",
                           "created": 1000 + number, "source": "Test"]).required("id")
        }
        try Core.call(["op": "vaultDisable"])
        let privateID = try Core.call(["op": "capture", "kind": "text", "text": syntheticSecret,
                                       "created": 1004, "source": "Test"]).required("id")
        try Core.call(["op": "declassify", "id": privateID])
        try Core.call(["op": "maintain", "syncEnabled": false])
        let first = try ArchiveIndex.search(query: "fixture", before: nil, limit: 2)
        try expect(first.more && first.items.map { $0.string("id") } == [ids[2], ids[1]])
        let next = try ArchiveIndex.search(query: "fixture", before: ["created": 1002, "id": ids[1]], limit: 2)
        try expect(!next.more && next.items.map { $0.string("id") } == [ids[0]])
        try expect(try ArchiveIndex.restore(privateID).string("class") == "private")
        try expect(try ArchiveIndex.restore(ids[0]).string("class") == "ordinary")
        let offline = directory.appending(path: "offline")
        try FileManager.default.moveItem(at: root, to: offline)
        let disconnected = try ArchiveIndex.search(query: "fixture", before: nil, limit: 4)
        try expect(disconnected.items.count == 3 && disconnected.problems.contains { $0.code == "storage_unavailable" })
        try expect(failure { try ArchiveIndex.restore(ids[1]) }?.coreCode == .storageUnavailable)
        // Confirm and quit immediately, with unrelated core work still queued.
        let app = App(profile: testProfile(directory, keychain: keychain))
        let drawer = Drawer(app)
        let release = DispatchSemaphore(value: 0)
        Core.background({ release.wait() }, then: { _ in })
        defer { release.signal() }
        drawer.deleteConfirmedArchive(ids[1])
        try expect(app.deletions.pending == nil && app.deletions.hidden.contains(ids[1]))
        app.deletions.finish()
        try expect(app.deletions.hidden.isEmpty)
        try expect(app.problems.entries[.deletion]?.contains { $0.code == "storage_unavailable" } == true)
        try FileManager.default.moveItem(at: offline, to: root)
        try expect(Problems.parse(try Core.call(["op": "maintain", "syncEnabled": false])).isEmpty)
        try expect(failure { try ArchiveIndex.restore(ids[1]) }?.coreCode == .notFound)
    case "missingPrivateKey":
        // A public key without its private key: secrets are kept as Private, never deposited.
        keychain.items[.vaultPublic] = try Core.call(["op": "keypair"]).required("publicKey")
        let opened = try open()
        try expect(opened.vault == nil && opened.vaultReason == VaultKeyDamage(.missing, tag: "").localizedDescription)
        try expect(failure { try Core.call(["op": "generate", "length": 24]) }?.coreCode == .vaultUnavailable)
        try expect(try secretClass() == "private")
    case "damagedWhileRunning":
        guard let keys = try open().vault else { throw Failure("Vault unavailable") }
        keychain.items[.vaultPrivate] = nil
        let error = failure { try Core.vault("vault", keys: keychain.store, vault: keys, context: LAContext()) }
        try expect(error is VaultKeyDamage)
        try expect(try secretClass() == "private")
        try expect(failure { try Core.call(["op": "generate"]) }?.coreCode == .vaultUnavailable)
    case "runtimeEnclave":
        guard #available(macOS 26, *), try open().vault != nil else { throw Failure("Vault unavailable") }
        let reset = try Startup.resetVault(db: db, store: keychain.store, context: LAContext(), enclave: testRecipient)
        let account = reset.keys.slot.enclave
        keychain.unreadable = [account]
        let failureReading = failure { try Core.vault("vault", keys: keychain.store, vault: reset.keys, context: LAContext()) }
        try expect(failureReading != nil && !(failureReading is VaultKeyDamage))
        keychain.unreadable = []
        try expect(try secretClass() == "secret")
        keychain.items[account] = nil
        let error = failure { try Core.vault("vault", keys: keychain.store, vault: reset.keys, context: LAContext()) }
        try expect(error is VaultKeyDamage)
        try expect(try secretClass() == "private")
    case "seed":
        let opened = try open()
        guard let keys = opened.vault else { throw Failure("Vault unavailable on first run") }
        try expect(keys.slot == .a && opened.vaultReason == nil)
        try usable(keys)
        try keychain.save(saved)
    case "restoredKey":
        let profile = testProfile(directory, keychain: keychain)
        guard let tag = keychain.tags[.vaultPrivate] else { throw Failure("Missing tag") }
        profile.preferences.set([tag], .vaultDamaged)
        guard let keys = try Startup.open(profile).vault else { throw Failure("Restored key still marked damaged") }
        try expect(profile.preferences.strings(.vaultDamaged).isEmpty)
        try usable(keys)
    case "noncanonicalReset":
        guard let keys = try open().vault else { throw Failure("Vault unavailable") }
        // Flip a padding bit. Foundation can still decode the original 32 bytes.
        let alphabet = Array("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/".utf8)
        var encoded = Array(keys.publicKey.utf8)
        guard encoded.count == 44, let last = alphabet.firstIndex(of: encoded[42]) else { throw Failure("Invalid test key") }
        encoded[42] = alphabet[last ^ 1]
        let damaged = String(decoding: encoded, as: UTF8.self)
        keychain.items[.vaultPublicB] = damaged
        try expect(try Startup.slotToKeep(.b, db: db, store: keychain.store) == .a)
        keychain.items[.vaultPublic] = damaged
        try expect(failure { try Startup.slotToKeep(.a, db: db, store: keychain.store) } != nil)
        keychain.items[.vaultPublicB] = nil
        try expect(try Startup.slotToKeep(.b, db: db, store: keychain.store) == .a)
        try recover(.a)
    case "incompleteReset":
        // Stopped after writing the new private key: the old keys stay in use.
        let pair = try Core.call(["op": "keypair"])
        keychain.items[.vaultSlots] = "a>b"
        keychain.items[.vaultPrivateB] = try pair.required("privateKey")
        keychain.tags[.vaultPrivateB] = VaultKeys.tag(try pair.required("publicKey"))
        let opened = try open()
        guard let keys = opened.vault else { throw Failure("Lost the vault after an incomplete reset") }
        try expect(keys.slot == .a && keychain.items[.vaultSlots] == "a" && keychain.items[.vaultPrivateB] == nil)
        try usable(keys)
    case "seedHybrid":
        guard #available(macOS 26, *) else { throw Failure("No software ML-KEM") }
        let recipient = try testRecipient()
        let opened = try Startup.open(testProfile(directory, keychain: keychain, enclave: { store, account, check in
            try check()
            let encoded = recipient.representation.base64EncodedString()
            try store.add(account, encoded, nil)
            return (recipient.publicKey, KeyItem.tag(of: encoded))
        }))
        try expect(opened.vault?.slot == .a && (try secretClass()) == "secret")
        let pair = try Core.call(["op": "keypair"])
        keychain.items[.vaultPrivateB] = try pair.required("privateKey")
        keychain.items[.vaultPublicB] = try pair.required("publicKey")
        keychain.tags[.vaultPrivateB] = VaultKeys.tag(try pair.required("publicKey"))
        keychain.items[.vaultEnclaveB] = try testRecipient().representation.base64EncodedString()
        keychain.items[.vaultSlots] = "a>b"
        try keychain.save(saved)
    case "migratedHybrid":
        guard #available(macOS 26, *) else { throw Failure("No software ML-KEM") }
        let migrated = testProfile(directory, keychain: keychain, enclave: { _, _, _ in
            throw Failure("Old hardware unavailable")
        })
        try expect(try Startup.open(migrated).vault == nil)
        try recover(.a, enclave: testRecipient)
    case "unfinishedHybrid":
        guard #available(macOS 26, *) else { throw Failure("No software ML-KEM") }
        let before = keychain.items[.vaultEnclave]
        let opened = try Startup.open(testProfile(directory, keychain: keychain, enclave: { store, account, _ in
            guard let value = try store.read(account), let data = Data(base64Encoded: value) else { throw Failure("Missing test key") }
            let key = try MLKEM768.PrivateKey(integrityCheckedRepresentation: data)
            return (key.publicKey.rawRepresentation, KeyItem.tag(of: value))
        }))
        try expect(opened.vault?.slot == .a && keychain.items[.vaultSlots] == "a")
        try expect(keychain.items[.vaultEnclave] == before && keychain.items[.vaultEnclaveB] == nil)
        try expect(try Core.call(["op": "vaultSummary"])["count"] as? Int == 1)
    case "abortedReset":
        keychain.items[.vaultPrivate] = nil
        let pair = try Core.call(["op": "keypair"])
        keychain.items[.vaultSlots] = "a>b"
        keychain.items[.vaultPrivateB] = try pair.required("privateKey")
        keychain.items[.vaultPublicB] = try pair.required("publicKey")
        keychain.tags[.vaultPrivateB] = VaultKeys.tag(try pair.required("publicKey"))
        try expect(try open().vault == nil)
        try recover(.a)
    case "unfinishedReset":
        // Complete new keys the core never switched to: the old binding still proves the original keys.
        let pair = try Core.call(["op": "keypair"])
        let publicKey = try pair.required("publicKey")
        keychain.items[.vaultSlots] = "a>b"
        keychain.items[.vaultPrivateB] = try pair.required("privateKey")
        keychain.items[.vaultPublicB] = publicKey
        keychain.tags[.vaultPrivateB] = VaultKeys.tag(publicKey)
        let opened = try open()
        guard let old = opened.vault else { throw Failure("Lost the original vault before a reset committed") }
        try expect(old.slot == .a && keychain.items[.vaultSlots] == "a" && keychain.items[.vaultPublicB] == nil)
        try usable(old)
        try expect(try secretClass() == "secret")
    case "commitHybrid":
        guard #available(macOS 26, *), try open().vault != nil else { throw Failure("Vault unavailable") }
        var store = keychain.store
        let set = store.set
        store.set = { account, value in
            if account == .vaultSlots && value == "b" { throw Failure("Simulated interruption") }
            try set(account, value)
        }
        let reset = try Startup.resetVault(db: db, store: store, context: LAContext(), enclave: testRecipient)
        try expect(reset.unfinished != nil && keychain.items[.vaultSlots] == "a>b")
        try expect(try secretClass() == "secret")
        try keychain.save(saved)
    case "preserveHybrid":
        try expect(try open().vault == nil)
        let before = keychain.items, tags = keychain.tags
        try expect(before[.vaultEnclaveB] != nil && before[.vaultEnclave] == nil)
        try expect(failure { try Startup.resetVault(db: db, store: keychain.store, context: LAContext(), enclave: nil) } != nil)
        try expect(keychain.items == before && keychain.tags == tags)
        try expect(failure { try Startup.resetVault(db: db, store: keychain.store, context: LAContext(),
                                                    enclave: { throw Failure("Enclave busy") }) } != nil)
        try expect(keychain.items == before && keychain.tags == tags)
        if #available(macOS 26, *) {
            try recover(.b, enclave: testRecipient)
        }
    case "committedReset":
        // The core switched, then selecting the new slot failed: the record still says a reset is running.
        guard let old = try open().vault else { throw Failure("Vault unavailable") }
        var store = keychain.store
        let set = store.set
        store.set = { account, value in
            if account == .vaultSlots && value == "b" { throw Failure("Keychain • simulated failure") }
            try set(account, value)
        }
        let reset = try Startup.resetVault(db: db, store: store, context: LAContext(), enclave: nil)
        try expect(reset.unfinished != nil && keychain.items[.vaultSlots] == "a>b" && keychain.items[.vaultPublic] == old.publicKey)
        try usable(reset.keys)
        try keychain.save(saved)
        // A second attempt must not discard the only live slot if selection still fails.
        try expect(failure { try Startup.resetVault(db: db, store: store, context: LAContext(), enclave: nil) } != nil)
        try usable(reset.keys)
        // The switch might have committed without the caller learning the outcome.
        // Until a new challenge succeeds even the stale slot stays intact.
        let before = keychain.items
        try expect(failure { try Startup.resetVault(db: db, store: keychain.store, context: LAContext(),
                                                    enclave: { throw Failure("Unavailable") }) } != nil)
        try expect(keychain.items == before)
        try usable(reset.keys)
    case "staleReset":
        keychain.items[.vaultSlots] = "b"
        keychain.items[.vaultPrivateB] = nil
        try expect(try open().vault == nil)
        try recover(.b)
    case "mixedReset":
        // Only the public item was replaced. Its nonmatch cannot prove
        // that the surviving private key is stale too.
        keychain.items[.vaultPublicB] = try Core.call(["op": "keypair"]).required("publicKey")
        try expect(try open().vault == nil)
        try expect(try Startup.slotToKeep(.a, db: db, store: keychain.store) == .b)
        keychain.tags[.vaultPrivateB] = nil
        try expect(try Startup.slotToKeep(.a, db: db, store: keychain.store) == .b)
        try recover(.b)
    case "damagedReset":
        keychain.items[.vaultPrivateB] = nil
        let pending = keychain.items[.vaultPublicB]
        let result = try open()
        try expect(result.vault == nil && keychain.items[.vaultPublicB] == pending && keychain.items[.vaultSlots] == "a>b")
        try expect(try secretClass() == "private")
        try recover(.b)
    case "resumeCommittedReset":
        let publicKey = keychain.items[.vaultPublicB]
        let opened = try open()
        guard let keys = opened.vault else { throw Failure("Did not resume a committed reset: \(opened.vaultReason ?? "")") }
        try expect(keys.slot == .b && keys.publicKey == publicKey && opened.problems.isEmpty)
        try expect(keychain.items[.vaultSlots] == "b" && keychain.items[.vaultPublic] == nil && keychain.items[.vaultPrivate] == nil)
        try usable(keys)
        try expect(try secretClass() == "secret")
    default:
        throw Failure("Unknown startup scenario")
    }
}

/// A login item can start behind a locked screen. History then waits for the
/// unlock instead of failing, and a locked Keychain is never taken for an empty one.
func verifyLockedStartup() throws {
    let keychain = FakeKeychain()
    keychain.locked = true
    for exists in [false, true] {
        try expect((failure { try Startup.keys(databaseExists: exists, store: keychain.store) } as? KeychainError)?.locked == true)
    }
    try expect(keychain.items.isEmpty)

    let opened = Startup.Opened(vault: nil, vaultReason: nil, problems: [])
    let lock = NSLock()
    var attempts = 0, outcomes: [Result<Startup.Opened, Error>] = []
    var during: () -> Void = {}
    var waits = 0, finished: [Result<Startup.Opened, Error>] = []
    let opener = HistoryOpener(open: {
        let outcome = lock.withLock { attempts += 1; return outcomes.removeFirst() }
        DispatchQueue.main.sync { during() }
        return try outcome.get()
    }, waiting: { waits += 1 }, finished: { finished.append($0) })
    let locked = Result<Startup.Opened, Error>.failure(KeychainError(status: errSecInteractionNotAllowed))

    // Locked: it waits, and goes back to waiting when it tried too early.
    outcomes = [locked, locked, .success(opened)]
    opener.start()
    try waitFor { waits == 1 }
    opener.unlocked()
    try waitFor { waits == 2 }
    try expect(finished.isEmpty && attempts == 2)
    opener.unlocked()
    try waitFor { finished.count == 1 }
    try expect((try? finished[0].get()) != nil && attempts == 3 && waits == 2)
    // Later unlocks leave open history alone.
    opener.unlocked()
    RunLoop.main.run(until: .now + 0.05)
    try expect(attempts == 3 && finished.count == 1)

    // An unlock during an attempt that still found the Keychain locked is not lost.
    outcomes = [locked, .success(opened)]
    during = { [weak opener] in
        during = {}
        opener?.unlocked()
    }
    opener.start()
    try waitFor { finished.count == 2 }
    try expect((try? finished[1].get()) != nil && attempts == 5 && waits == 2)

    // Every other failure is reported at once.
    outcomes = [.failure(KeychainError(status: errSecNotAvailable)), .failure(Startup.MissingHistoryKey())]
    opener.start()
    try waitFor { finished.count == 3 }
    opener.start()
    try waitFor { finished.count == 4 }
    try expect(attempts == 7 && waits == 2)
    try expect(failure { try finished[3].get() } is Startup.MissingHistoryKey)

    // A dropped unlock notification only delays it, and nothing runs after it opened.
    attempts = 0
    waits = 0
    outcomes = [locked, locked, .success(opened)]
    let unnotified = HistoryOpener(interval: 0.02, open: {
        try lock.withLock { attempts += 1; return outcomes.removeFirst() }.get()
    }, waiting: { waits += 1 }, finished: { finished.append($0) })
    unnotified.start()
    try waitFor { finished.count == 5 }
    RunLoop.main.run(until: .now + 0.1)
    try expect((try? finished[4].get()) != nil && attempts == 3 && waits == 2 && finished.count == 5)
}

func verifyInterruptedMoves(_ workspace: URL) throws {
    let files = FileManager.default
    let suffixes = ["-journal", "-wal", "-shm", ".spool", ""]
    for step in 0...suffixes.count {
        let directory = workspace.appending(path: "move-\(step)")
        try files.createDirectory(at: directory, withIntermediateDirectories: false)
        let fake = FakeKeychain()
        fake.items[.cloudEnabled] = "enabled"
        let profile = testProfile(directory, keychain: fake)
        let db = Startup.database(in: directory)
        func file(_ suffix: String) -> URL { URL(fileURLWithPath: db.path + suffix) }
        func payload(_ base: String, _ suffix: String) -> URL {
            let path = file(base + suffix)
            return suffix == ".spool" ? path.appending(path: "attachment") : path
        }
        try files.createDirectory(at: file(".spool"), withIntermediateDirectories: false)
        for suffix in suffixes { try Data(("original" + suffix).utf8).write(to: payload("", suffix)) }
        if step == 0 {
            try Data().write(to: file(".moved-check-shm"))
            try expect(failure { try Startup.moveAside(profile, stamp: "check") } is Failure)
            try expect(files.fileExists(atPath: file("-journal").path) && fake.items[.cloudEnabled] != nil)
            continue
        }
        var moves = 0
        try expect(failure {
            try Startup.moveAside(profile, stamp: "check") {
                moves += 1
                if moves == step { throw Failure("Stop after rename") }
            }
        } is Failure)
        try expect(moves == step)
        let seed = try Startup.resumeMove(profile)
        try expect(seed?.archive == "" && seed?.blobs != profile.preferences.blobs(in: directory))
        try expect(fake.items[.cloudEnabled] == nil)
        fake.items[.cloudEnabled] = "enabled"
        try expect(try Startup.resumeMove(profile) == seed && fake.items[.cloudEnabled] != nil)
        for suffix in suffixes {
            try expect(!files.fileExists(atPath: file(suffix).path))
            try expect(try Data(contentsOf: payload(".moved-check", suffix)) == Data(("original" + suffix).utf8))
        }
    }
}
