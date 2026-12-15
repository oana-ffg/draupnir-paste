import AppKit
import CryptoKit
import LocalAuthentication

func expect(_ condition: Bool, line: Int = #line) throws {
    guard condition else { throw Failure("Check failed at line \(line)") }
}

/// A Keychain in memory.
final class FakeKeychain {
    var items: [Keychain.Account: String] = [:]
    /// Reads of these accounts fail, as a damaged Keychain does.
    var unreadable: Set<Keychain.Account> = []

    var store: Startup.KeyStore {
        Startup.KeyStore(read: { [self] account in
            if unreadable.contains(account) { throw Failure("Keychain • simulated failure") }
            return items[account]
        }, add: { [self] account, value in
            try expect(items[account] == nil)
            items[account] = value
        }, replace: { [self] account, value in items[account] = value })
    }
}

func verifyKeySetup() throws {
    let fresh = FakeKeychain()
    let created = try Startup.keys(databaseExists: false, store: fresh.store)
    try expect(fresh.items.count == 3 && fresh.items[.history] == created.history)
    try expect(created.vault == .key(fresh.items[.vaultPublic] ?? ""))
    try expect(Data(base64Encoded: created.history)?.count == 32)
    let pair = try Core.call(["op": "keypair"])
    let original = try pair.required("privateKey")
    let expected = try pair.required("publicKey")
    for interruptedAfter in [Keychain.Account.vaultPrivate, .vaultPublic] {
        let keychain = FakeKeychain()
        keychain.items[.vaultPrivate] = original
        if interruptedAfter == .vaultPublic { keychain.items[.vaultPublic] = expected }
        // Existing storage without its history key: nothing is created or replaced.
        do {
            _ = try Startup.keys(databaseExists: true, store: keychain.store)
            throw Failure("Accepted existing storage without its history key")
        } catch is Startup.MissingHistoryKey {}
        try expect(keychain.items[.history] == nil && keychain.items.count == (interruptedAfter == .vaultPublic ? 2 : 1))
        // Interrupted first-run setup resumes with the same vault key.
        let first = try Startup.keys(databaseExists: false, store: keychain.store)
        try expect(first.vault == .key(expected) && keychain.items[.vaultPrivate] == original)
        keychain.unreadable = [.vaultPrivate]
        let next = try Startup.keys(databaseExists: true, store: keychain.store)
        try expect(first == next)
    }
    // Vault key problems leave history usable.
    let damaged = FakeKeychain()
    damaged.items[.history] = created.history
    damaged.unreadable = [.vaultPublic]
    let degraded = try Startup.keys(databaseExists: true, store: damaged.store)
    try expect(degraded.history == created.history && degraded.vault == .unavailable("Keychain • simulated failure"))
    damaged.unreadable = []
    let missing = try Startup.keys(databaseExists: true, store: damaged.store)
    guard case .unavailable = missing.vault else { throw Failure("Created vault keys for existing storage") }
    try expect(damaged.items.count == 1)
}

/// Startup in a private directory: refusals that offer a way out, moving a
/// database aside, a failing Secure Enclave, and the vault reset. Leaves
/// history open with a working vault. Returns the vault's Keychain.
func verifyStartup(_ directory: URL, recipient: (() throws -> Startup.EnclaveKey)?) throws -> FakeKeychain {
    let lock = try InstanceLock(directory: directory)
    do {
        _ = try InstanceLock(directory: directory)
        throw Failure("A second instance took the lock")
    } catch InstanceLock.Failure.running {}
    let db = Startup.database(in: directory)
    let damaged = Data((0..<4096).map { _ in UInt8.random(in: 0...255) })
    try damaged.write(to: db)
    let keychain = FakeKeychain()
    do {
        _ = try Startup.open(directory: directory, store: keychain.store, enclave: nil)
        throw Failure("Opened existing storage without its key")
    } catch is Startup.MissingHistoryKey {}
    try expect(keychain.items.isEmpty)
    keychain.items[.history] = Data((0..<32).map { _ in UInt8.random(in: 0...255) }).base64EncodedString()
    do {
        _ = try Startup.open(directory: directory, store: keychain.store, enclave: nil)
        throw Failure("Opened a database with the wrong key")
    } catch let error as CoreError where error.code == .unauthorized {}
    // Side files move with the database, under names SQLite pairs with the moved file.
    try Data("hot journal".utf8).write(to: URL(fileURLWithPath: db.path + "-journal"))
    let moved = try Startup.moveAside(db, stamp: "test")
    let manager = FileManager.default
    try expect(moved.lastPathComponent == "history.db.moved-test" && (try Data(contentsOf: moved)) == damaged)
    try expect(try Data(contentsOf: URL(fileURLWithPath: moved.path + "-journal")) == Data("hot journal".utf8))
    try expect(!manager.fileExists(atPath: db.path) && !manager.fileExists(atPath: db.path + "-journal"))
    do {
        _ = try Startup.moveAside(db, stamp: "test")
        throw Failure("Moved a database that does not exist")
    } catch is CocoaError {}
    try expect(manager.fileExists(atPath: moved.path + "-journal"))

    // A failing Secure Enclave leaves only the vault unavailable.
    let opened = try Startup.open(directory: directory, store: keychain.store,
                                  enclave: { _ in throw Failure("Simulated Secure Enclave failure") })
    try expect(opened.vaultReason == "Simulated Secure Enclave failure")
    try Core.call(["op": "list"])
    do {
        try Core.call(["op": "generate", "length": 24])
        throw Failure("Used an unavailable vault")
    } catch let error as CoreError where error.code == .vaultUnavailable {}
    let previous = keychain.items[.vaultPublic]
    try Startup.resetVault(store: keychain.store, enclave: recipient)
    try expect(keychain.items[.vaultPublic] != previous && (keychain.items[.vaultEnclave] != nil) == (recipient != nil))
    withExtendedLifetime(lock) {}
    return keychain
}

func verifyProblems() throws {
    var saved: [String: Any] = [:], notified: [String] = [], changes = 0
    var clock = Date(timeIntervalSince1970: 1_800_000_000)
    func make() -> Problems {
        let problems = Problems(saved: saved, save: { saved = $0 }, notify: { notified.append($0) }, now: { clock })
        problems.changed = { changes += 1 }
        return problems
    }
    var problems = make()
    problems.report(.maintenance, code: "storage_unavailable", "Archive storage is not connected.")
    problems.report(.vault, code: "vault_unavailable", "The Sensitive Vault is unavailable.")
    try expect(notified == ["The Sensitive Vault is unavailable."] && changes == 2)
    try expect(problems.all.map(\.code) == ["vault_unavailable", "storage_unavailable"])
    // Reported again: still one notification. Storage problems notify after a day.
    problems.report(.vault, code: "vault_unavailable", "The Sensitive Vault is unavailable.")
    clock += 23 * 3600
    problems.report(.maintenance, code: "storage_unavailable", "Archive storage is not connected.")
    try expect(notified.count == 1)
    clock += 2 * 3600
    problems.report(.maintenance, code: "storage_unavailable", "Archive storage is not connected.")
    problems.report(.maintenance, code: "storage_unavailable", "Archive storage is not connected.")
    try expect(notified.count == 2)
    // A source's new report replaces its old one; other kinds never notify.
    problems.set(.history, [.init(code: "storage_unavailable", message: "a"), .init(code: "error", message: "b")])
    problems.set(.history, [.init(code: "error", message: "c")])
    try expect(problems.entries[.history]?.map(\.message) == ["c"] && notified.count == 2)
    // Sync failing for six hours notifies once.
    problems.report(.sync, code: "offline", "Offline")
    clock += 7 * 3600
    problems.report(.sync, code: "offline", "Offline")
    try expect(notified.last == "Offline" && notified.count == 3)
    // A restart neither repeats a notification nor resets a problem's age.
    problems = make()
    problems.report(.vault, code: "vault_unavailable", "The Sensitive Vault is unavailable.")
    try expect(notified.count == 3)
    // A cleared problem that comes back is new.
    problems.clear(.vault)
    try expect(problems.entries[.vault] == nil && problems.all.isEmpty)
    problems.report(.vault, code: "vault_unavailable", "The Sensitive Vault is unavailable.")
    try expect(notified.count == 4)
    try expect(Problems.parse(["problems": [["code": "storage_unavailable", "message": "m"]]]).map(\.code) == ["storage_unavailable"])
}

// Exercise Rust encapsulation and the Swift binary-key bridge on physical
// Macs as well as CI machines where only the software KEM is available.
@available(macOS 26, *)
func testRecipient() throws -> (Startup.EnclaveKey, (Data) throws -> SymmetricKey) {
    if SecureEnclave.isAvailable {
        let context = LAContext()
        context.interactionNotAllowed = true
        let guarded = try VaultEnclave.create(context)
        let challenge = try guarded.publicKey.encapsulate()
        let fresh = LAContext()
        fresh.interactionNotAllowed = true
        let reopened = try VaultEnclave.PrivateKey(dataRepresentation: guarded.dataRepresentation, authenticationContext: fresh)
        do {
            _ = try reopened.decapsulate(challenge.encapsulated)
            throw Failure("Opened a protected key without user presence")
        } catch let error as NSError where error.code == LAError.notInteractive.rawValue || error.code == Int(errSecInteractionNotAllowed) {
            // Expected: this test must never present an authentication prompt.
        }
        let key = try VaultEnclave.PrivateKey(authenticationContext: context)
        return (.init(representation: key.dataRepresentation, publicKey: key.publicKey.rawRepresentation),
                { try key.decapsulate($0) })
    }
    let key = try MLKEM768.PrivateKey.generate()
    return (.init(representation: key.integrityCheckedRepresentation, publicKey: key.publicKey.rawRepresentation),
            { try key.decapsulate($0) })
}

func verify(workspace: URL) throws {
    let store = workspace.appending(path: "store.json")
    let time = Date.now.timeIntervalSinceReferenceDate
    let record: JSON = ["type": "link", "text": "https://example.org", "id": "test-history", "createdAt": time]
    let blocked: JSON = ["type": "text", "text": "excluded", "sourceBundleID": "excluded", "id": "test-denied", "createdAt": time]
    let escape: JSON = ["type": "image", "imageFileName": "../store.json", "id": "test-image", "createdAt": time]
    let source: JSON = ["history": [record, blocked, escape], "pinboards": [["name": "Sites", "items": [record]]]]
    let original = try JSONSerialization.data(withJSONObject: source)
    try original.write(to: store)
    var recipient: Startup.EnclaveKey?
    var decapsulate: ((Data) throws -> SymmetricKey)?
    if #available(macOS 26, *) {
        (recipient, decapsulate) = try testRecipient()
    }
    let directory = workspace.appending(path: "data")
    let keychain = try verifyStartup(directory, recipient: recipient.map { key in { key } })
    let database = Startup.database(in: directory)
    func migrate() throws -> Pesty.Summary {
        try Pesty.migrate(from: workspace, denied: ["excluded"], ocr: { _ in throw Failure("Unexpected OCR") }, capture: Core.call)
    }
    let first = try migrate()
    try expect(first.saved == 1 && first.duplicates == 1 && first.excluded == 1 && first.failed == 1)
    let second = try migrate()
    try expect(second.saved == 0 && second.duplicates == 2 && second.excluded == 1 && second.failed == 1)
    try expect(Data(contentsOf: store) == original)
    guard let items = try Core.call(["op": "list", "board": "Sites"])["items"] as? [JSON], let clip = items.first else {
        throw Failure("Missing import")
    }
    try expect(items.count == 1 && clip.string("kind") == "url" && clip["pinned"] as? Bool == true)
    try expect(!Data(contentsOf: database).starts(with: "SQLite format".utf8))
    let generated = try Core.call(["op": "generate", "length": 24])
    guard let privateKey = keychain.items[.vaultPrivate] else { throw Failure("Missing vault key") }
    let encoded = Data(privateKey.utf8)
    let id = try generated.required("id")
    let vault = try Core.unlock("vault", id: "", encoded: encoded, entry: nil)
    var entry: SymmetricKey?
    if let decapsulate {
        let challenge = try Core.call(["op": "vaultChallenge", "id": id]).required("encapsulation")
        guard let raw = Data(base64Encoded: challenge) else { throw Failure("Invalid challenge") }
        entry = try decapsulate(raw)
        do {
            _ = try Core.unlock("reveal", id: id, encoded: encoded, entry: nil)
            throw Failure("Vault accepted an absent hardware secret")
        } catch let error as CoreError where error.code == .unauthorized {}
    }
    let revealed = try Core.unlock("reveal", id: id, encoded: encoded, entry: entry).item()
    try expect(revealed.string("text").count == 24)
    try expect((vault["items"] as? [JSON])?.first?.string("id") == generated.string("id"))
    let rejected = try JSONSerialization.jsonObject(with: Core.agent(Data(#"{"op":"vault"}"#.utf8))) as? JSON
    try expect(rejected?["ok"] as? Bool == false)
    _ = NSApplication.shared
    let app = App()
    let drawer = Drawer(app)
    drawer.show(Array(repeating: clip, count: 8), labels: ["Sites"])
    guard let content = drawer.contentView else { throw Failure("Missing drawer content") }
    content.layoutSubtreeIfNeeded()
    func descendants(_ view: NSView) -> [NSView] { [view] + view.subviews.flatMap(descendants) }
    let cards = descendants(content).compactMap { $0 as? Card }
    try expect(cards.count == 8)
    try expect(cards[0].frame.width == 222 && cards[0].frame.height == 158)
    try expect(!cards[0].visibleRect.isEmpty)
    try expect(cards.last?.visibleRect.isEmpty == true)
    if let bitmap = content.bitmapImageRepForCachingDisplay(in: content.bounds) {
        content.cacheDisplay(in: content.bounds, to: bitmap)
        try bitmap.representation(using: .png, properties: [:])?.write(to: workspace.appending(path: "drawer.png"))
    }
    drawer.hide()
    try expect(descendants(content).compactMap { $0 as? Card }.isEmpty)
    try expect(app.settings.frame.height < 760)
}

do {
    try verifyKeySetup()
    try verifyProblems()
    try verify(workspace: URL(fileURLWithPath: CommandLine.arguments[1]))
    print("Synthetic startup, problems, Pesty, SQLCipher, vault, IPC restrictions and drawer checks passed.")
} catch {
    print(error.localizedDescription)
    exit(1)
}
