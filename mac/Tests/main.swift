import AppKit
import CryptoKit
import LocalAuthentication

func expect(_ condition: Bool, line: Int = #line) throws {
    guard condition else { throw Failure("Check failed at line \(line)") }
}

/// The error `body` throws, or nil when it succeeds.
func failure<T>(_ body: () throws -> T) -> Error? {
    do {
        _ = try body()
        return nil
    } catch { return error }
}

/// A Keychain in memory whose reads of some accounts fail, as a damaged Keychain's do.
final class FakeKeychain {
    private let memory = MemoryKeychain()
    var items: [Keychain.Account: String] {
        get { memory.items }
        set { memory.items = newValue }
    }
    var unreadable: Set<Keychain.Account> = []
    /// Every read fails, as behind a locked screen.
    var locked = false
    /// Adding, setting or deleting these fails.
    var unwritable: Set<Keychain.Account> = []
    /// Called before every read, on the reading thread.
    var onRead: (Keychain.Account) -> Void = { _ in }

    var tags: [Keychain.Account: String] {
        get { memory.tags }
        set { memory.tags = newValue }
    }

    var store: KeyStore {
        var store = memory.store
        let read = store.readData
        store.readData = { [self] account, context in
            onRead(account)
            if locked { throw KeychainError(status: errSecInteractionNotAllowed) }
            if unreadable.contains(account) { throw Failure("Keychain • simulated failure") }
            return try read(account, context)
        }
        let (add, set, delete) = (store.add, store.set, store.delete)
        store.add = { [self] account, value, tag in
            if unwritable.contains(account) { throw Failure("Keychain • simulated write failure") }
            try add(account, value, tag)
        }
        store.set = { [self] account, value in
            if unwritable.contains(account) { throw Failure("Keychain • simulated write failure") }
            try set(account, value)
        }
        store.delete = { [self] account in
            if unwritable.contains(account) { throw Failure("Keychain • simulated write failure") }
            try delete(account)
        }
        return store
    }

    /// Kept in a file, for a startup that runs in another process.
    func save(_ file: URL) throws {
        let saved = ["items": Dictionary(uniqueKeysWithValues: items.map { ($0.key.rawValue, $0.value) }),
                     "tags": Dictionary(uniqueKeysWithValues: tags.map { ($0.key.rawValue, $0.value) })]
        try JSONSerialization.data(withJSONObject: saved).write(to: file)
    }

    static func load(_ file: URL) throws -> FakeKeychain {
        guard let saved = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: [String: String]]
        else { throw Failure("Invalid saved keychain") }
        let keychain = FakeKeychain()
        for (name, value) in saved["items"] ?? [:] { keychain.items[Keychain.Account(rawValue: name)!] = value }
        for (name, value) in saved["tags"] ?? [:] { keychain.tags[Keychain.Account(rawValue: name)!] = value }
        return keychain
    }
}

/// A profile in `directory` with keys from `keychain`, as the probe's but with a given Secure Enclave.
/// Notifications go to `notify` instead of the system.
func testProfile(_ directory: URL, keychain: FakeKeychain = FakeKeychain(),
                 enclave: Startup.Prepare? = nil, notify: @escaping (String) -> Void = { _ in }) -> Profile {
    Profile(directory: directory, preferences: .memory(), keys: keychain.store, enclave: enclave,
            pasteboard: NSPasteboard(name: .init("org.draupnir.test." + UUID().uuidString)),
            notify: { message, completed in notify(message); completed(nil) }, probe: false)
}

/// A blank PNG.
func png(width: Int, height: Int) throws -> Data {
    guard let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: width, pixelsHigh: height,
                                        bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                        colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0),
          let data = bitmap.representation(using: .png, properties: [:]) else { throw Failure("Cannot draw a test image") }
    return data
}

func verifyKeySetup() throws {
    let fresh = FakeKeychain()
    let created = try Startup.keys(databaseExists: false, store: fresh.store)
    try expect(fresh.items.count == 3 && fresh.items[.history] == created.history)
    try expect(created.vault == .ready(VaultKeys(slot: .a, publicKey: fresh.items[.vaultPublic] ?? "")))
    try expect(fresh.tags[.vaultPrivate] == VaultKeys.tag(fresh.items[.vaultPublic] ?? ""))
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
        try expect(first.vault == .ready(VaultKeys(slot: .a, publicKey: expected)) && keychain.items[.vaultPrivate] == original)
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
    try verifyVaultKeyChecks(pair)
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
        _ = try Startup.open(testProfile(directory, keychain: keychain))
        throw Failure("Opened existing storage without its key")
    } catch is Startup.MissingHistoryKey {}
    try expect(keychain.items.isEmpty)
    keychain.items[.history] = Data((0..<32).map { _ in UInt8.random(in: 0...255) }).base64EncodedString()
    do {
        _ = try Startup.open(testProfile(directory, keychain: keychain))
        throw Failure("Opened a database with the wrong key")
    } catch let error as CoreError where error.code == .unauthorized {}
    // Side files move with the database, under names SQLite pairs with the moved file.
    try Data("hot journal".utf8).write(to: URL(fileURLWithPath: db.path + "-journal"))
    let moved = try Startup.moveAside(testProfile(directory, keychain: keychain), stamp: "test")
    let manager = FileManager.default
    try expect(moved.lastPathComponent == "history.db.moved-test" && (try Data(contentsOf: moved)) == damaged)
    try expect(try Data(contentsOf: URL(fileURLWithPath: moved.path + "-journal")) == Data("hot journal".utf8))
    try expect(!manager.fileExists(atPath: db.path) && !manager.fileExists(atPath: db.path + "-journal"))
    try expect(failure { try Startup.moveAside(testProfile(directory, keychain: keychain), stamp: "test") } is Failure)
    try expect(manager.fileExists(atPath: moved.path + "-journal"))

    // A failing Secure Enclave leaves only the vault unavailable.
    let opened = try Startup.open(testProfile(directory, keychain: keychain,
                                              enclave: { _, _, _ in throw Failure("Simulated Secure Enclave failure") }))
    try expect(opened.vaultReason == "Simulated Secure Enclave failure")
    try Core.call(["op": "list"])
    do {
        try Core.call(["op": "generate", "length": 24])
        throw Failure("Used an unavailable vault")
    } catch let error as CoreError where error.code == .vaultUnavailable {}
    let previous = keychain.items[.vaultPublic]
    // A pre-commit write failure must not block a subsequent reset with no active slot.
    var partial = keychain.store
    let add = partial.add
    partial.add = { account, value, tag in
        if account == .vaultPrivateB { throw Failure("Private key write failed") }
        try add(account, value, tag)
    }
    try expect(failure { try Startup.resetVault(db: db, store: partial, context: LAContext(), enclave: recipient) } != nil)
    try expect(try !VaultSlot.b.exists(keychain.store))
    if let key = try recipient?() {
        let wrong = Startup.EnclaveKey(representation: key.representation, publicKey: key.publicKey,
                                       decapsulate: { _ in SymmetricKey(size: .bits256) })
        try expect(failure { try Startup.resetVault(db: db, store: keychain.store, context: LAContext(), enclave: { wrong }) }?.coreCode == .unauthorized)
        try expect(keychain.items[.vaultPublic] == previous)
        try expect(keychain.items[.vaultSlots] == "a" && keychain.items[.vaultPrivateB] == nil)
    }
    let reset = try Startup.resetVault(db: db, store: keychain.store, context: LAContext(), enclave: recipient)
    try expect(reset.unfinished == nil && reset.keys.slot == .b && keychain.items[.vaultSlots] == "b")
    try expect(keychain.items[.vaultPublicB] == reset.keys.publicKey && reset.keys.publicKey != previous)
    try expect(keychain.items[.vaultPublic] == nil && keychain.items[.vaultPrivate] == nil)
    try expect((keychain.items[.vaultEnclaveB] != nil) == (recipient != nil))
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
    try expect(problems.entries[.vault] == nil && problems.entries[.maintenance]?.count == 1)
    problems.report(.vault, code: "vault_unavailable", "The Sensitive Vault is unavailable.")
    try expect(notified.count == 4)
    problems = make()
    problems.clear(.vault)
    problems.report(.vault, code: "vault_unavailable", "Second failure")
    try expect(notified.count == 5)
    problems.clear(.sync)
    problems.report(.sync, code: "offline", "Offline")
    clock += 5 * 3600
    problems.report(.sync, code: "error", "Never store this text")
    try expect(!String(describing: saved).contains("Never store"))
    clock += 3600
    problems.checkDeadlines()
    problems.checkDeadlines()
    try expect(notified.count == 6 && notified.last == "Never store this text")
    // A stopped sync is reported immediately. A subsequent outage gets its
    // own six hours and notification, including across restarts.
    for code in ["update_required", "account_key_mismatch", "account_mismatch", "invalid", "unauthorized"] {
        let start = notified.count
        problems.report(.sync, code: code, "Stopped")
        try expect(notified.count == start + 1 && notified.last == "Stopped")
        clock += 3600
        problems = make()
        problems.report(.sync, code: "offline", "Offline")
        clock += 6 * 3600 - 1
        problems.checkDeadlines()
        try expect(notified.count == start + 1)
        clock += 1
        problems.checkDeadlines()
        problems.checkDeadlines()
        try expect(notified.count == start + 2 && notified.last == "Offline")
    }
    // Waiting for the Keychain at launch keeps the age of a history problem.
    problems.report(.history, code: "storage_unavailable", "Disconnected")
    let known = notified.count
    clock += 23 * 3600
    problems = make()
    problems.report(.keychain, code: "error", "Locked")
    problems = make()
    problems.clear(.keychain)
    problems.report(.history, code: "storage_unavailable", "Disconnected")
    try expect(notified.count == known && problems.entries[.keychain] == nil)
    clock += 3600
    problems.checkDeadlines()
    problems.checkDeadlines()
    try expect(notified.count == known + 1 && notified.last == "Disconnected")
    problems.clear(.history)
    problems.report(.notifications, code: "error", "Synthetic failure")
    let fresh = problems.entries[.notifications]?.first?.action
    problems = make()
    problems.entries[.notifications]?.first?.action?.perform()
    try expect(fresh != nil && problems.entries[.notifications] == nil)
    try expect(Problems.parse(["problems": [["code": "storage_unavailable", "message": "m"]]]).map(\.code) == ["storage_unavailable"])
}

// Exercise Rust encapsulation using only a synthetic software recipient.
@available(macOS 26, *)
func testRecipient() throws -> Startup.EnclaveKey {
    let key = try MLKEM768.PrivateKey.generate()
    return .init(representation: key.integrityCheckedRepresentation, publicKey: key.publicKey.rawRepresentation,
                 decapsulate: { try key.decapsulate($0) })
}

/// The socket enters Rust directly, even while the Swift background queue is busy.
func verifyAgentDispatch() throws {
    let entered = DispatchSemaphore(value: 0), release = DispatchSemaphore(value: 0)
    var held: Result<Bool, Error>?
    Core.background({
        entered.signal()
        return release.wait(timeout: .now() + 5) == .success
    }, then: { held = $0 })
    try expect(entered.wait(timeout: .now() + 5) == .success)
    let query: JSON = ["op": "config", "agent": "test", "requestId": UUID().uuidString,
                       "deadline": Int((Date.now.timeIntervalSince1970 + 5) * 1000)]
    let reply = Core.agent(try JSONSerialization.data(withJSONObject: query))
    release.signal()
    try waitFor { held != nil }
    try expect(try held?.get() == true)
    try expect((try JSONSerialization.jsonObject(with: reply) as? JSON)?["ok"] as? Bool == true)
}

func verify(workspace: URL) throws {
    let store = workspace.appending(path: "store.json")
    let time = Date.now.timeIntervalSinceReferenceDate
    let record: JSON = ["type": "link", "text": "https://example.org", "id": "test-history", "createdAt": time]
    let blocked: JSON = ["type": "text", "text": "excluded", "sourceBundleID": "excluded", "id": "test-denied", "createdAt": time]
    let escape: JSON = ["type": "image", "imageFileName": "../store.json", "id": "test-image", "createdAt": time]
    let picture: JSON = ["type": "image", "imageFileName": "picture.png", "id": "test-picture", "createdAt": time]
    let source: JSON = ["history": [record, blocked, escape, picture], "pinboards": [["name": "Sites", "items": [record]]]]
    let original = try JSONSerialization.data(withJSONObject: source)
    try original.write(to: store)
    let images = workspace.appending(path: "images")
    try FileManager.default.createDirectory(at: images, withIntermediateDirectories: false)
    try png(width: 640, height: 480).write(to: images.appending(path: "picture.png"))
    var recipient: Startup.EnclaveKey?
    if #available(macOS 26, *) {
        recipient = try testRecipient()
    }
    let directory = workspace.appending(path: "data")
    let keychain = try verifyStartup(directory, recipient: recipient.map { key in { key } })
    let database = Startup.database(in: directory)
    func migrate() throws -> Pesty.Summary {
        try Pesty.migrate(from: workspace, denied: ["excluded"], ocr: { _ in throw Failure("Unexpected OCR") }, capture: Core.call)
    }
    let first = try migrate()
    try expect(first.saved == 1 && first.duplicates == 1 && first.excluded == 1 && first.failed == 1)
    // An image whose text cannot be checked is kept as a possible secret, with its preview.
    try expect(first.kept == 1)
    let second = try migrate()
    try expect(second.saved == 0 && second.kept == 0 && second.duplicates == 3 && second.excluded == 1 && second.failed == 1)
    try expect(Data(contentsOf: store) == original)
    let imported = (try Core.call(["op": "list", "board": "private"])["items"] as? [JSON])?.first
    try expect(imported?.string("kind") == "png" && imported?["thumb"] as? Bool == true)
    guard let items = try Core.call(["op": "list", "label": "Sites"])["items"] as? [JSON], let clip = items.first else {
        throw Failure("Missing import")
    }
    try expect(items.count == 1 && clip.string("kind") == "url" && clip["pinned"] as? Bool == true)
    try expect(!Data(contentsOf: database).starts(with: "SQLite format".utf8))
    let generated = try Core.call(["op": "generate", "length": 24])
    guard let privateKey = keychain.items[.vaultPrivateB] else { throw Failure("Missing vault key") }
    let encoded = Data(privateKey.utf8)
    let id = try generated.required("id")
    let vault = try Core.unlock("vault", id: "", encoded: encoded, entry: nil)
    var entry: SymmetricKey?
    if let decapsulate = recipient?.decapsulate {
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
    try verifyAgentDispatch()
    try verifyIsolatedStartups(workspace)
    try verifyThumbnails()
    try verifySyncCore(workspace)
    try verifyLock(workspace)
    try verifyDrawer(workspace)
    try verifyDrawerKeys(workspace)
    try verifyPestyConflicts(workspace)
    try verifyInterruptedMoves(workspace)
    try verifyStorage(workspace)
    try verifyArchiveCore()
    let locations = try StorageLocations.read()
    try expect(locations.blobs.hasPrefix(directory.appending(path: "Images-").path) && locations.archive.isEmpty)
    for code in ["account_key_mismatch", "account_unverified", "update_required", "worker_outdated"] {
        let error = CoreError(reply: ["ok": false, "code": code, "error": "Generic failure"])
        try expect(error?.code.rawValue == code && error?.localizedDescription != "Generic failure")
    }
    try verifyCommandLineTool(workspace)
    try verifySettingsWindow(workspace)
    try verifySettingsSizing(workspace)
}

/// Previews with the real core: a clip without a thumbnail (as from sync)
/// gets one made once from its original; afterwards it is read back, and a
/// kept or unusable preview is not fetched again.
func verifyThumbnails() throws {
    func capture(_ data: Data) throws -> String {
        try Core.call(["op": "capture", "kind": "png", "data": data.base64EncodedString(), "source": "Test"]).required("id")
    }
    func listed(_ id: String) throws -> JSON {
        let items = try Core.call(["op": "list", "limit": 200])["items"] as? [JSON] ?? []
        guard let item = items.first(where: { $0.string("id") == id }) else { throw Failure("Missing clip \(id)") }
        return item
    }
    func preview(_ thumbnails: Thumbnails, _ id: String) throws -> Result<Data, Error> {
        var outcome: Result<Data, Error>?
        thumbnails.preview(of: try listed(id)) { outcome = $0 }
        let deadline = Date.now + 20
        while outcome == nil && Date.now < deadline { RunLoop.main.run(until: .now + 0.01) }
        guard let outcome else { throw Failure("No preview for \(id)") }
        return outcome
    }
    let lock = NSLock()
    var calls: [String] = []
    let counting: Thumbnails.Call = { request in
        lock.withLock { calls.append(request.string("op")) }
        return try Core.call(request)
    }
    let synced = try capture(png(width: 1200, height: 800))
    try expect(try listed(synced)["thumb"] as? Bool == false)
    let first = Thumbnails(call: counting)
    let made = try preview(first, synced).get()
    try expect(calls == ["get", "setThumbnail", "privacy"] && (try listed(synced))["thumb"] as? Bool == true)
    try expect(try Images.preview(made, side: Card.previewSide).width == Card.previewSide)
    try expect(try preview(first, synced).get() == made && calls.last == "privacy" && calls.count == 4)
    try expect(try preview(Thumbnails(call: counting), synced).get() == made && calls.last == "thumbnail")
    let snapshot = try listed(synced)
    var isPrivate = false, delivered = false
    let scoped = Thumbnails { request in
        if request.string("op") == "privacy" { return ["private": isPrivate] }
        return try counting(request)
    }
    try expect(try preview(scoped, synced).get() == made)
    isPrivate = true
    try expect(failure { try preview(scoped, synced).get() }?.coreCode == .refused)
    // Purge before a queued completion can reach the main thread.
    scoped.preview(of: snapshot) { _ in delivered = true }
    scoped.purge()
    try expect(try preview(scoped, synced).get() == made && !delivered && calls.last == "thumbnail")
    let damaged = try capture(Data([137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3]))
    let before = calls.count
    for _ in 0..<2 {
        guard case .failure(let error) = try preview(first, damaged), error as? Images.Failure == .unreadable else {
            throw Failure("Previewed a damaged image")
        }
    }
    try expect(calls.count == before + 1)
}

/// Selection by ID, ⌘-numbers from the cards, masked possible secrets, and
/// counting what arrived above the loaded first page.
func verifyDrawer(_ workspace: URL) throws {
    _ = NSApplication.shared
    let app = App(profile: testProfile(workspace))
    let drawer = Drawer(app)
    func clip(_ id: String, created: Int, possibleSecret: Bool = false) -> JSON {
        ["id": id, "kind": "text", "text": "Clip \(id)", "created": created, "source": "Test", "private": possibleSecret]
    }
    let page = (1...8).map { clip("c\($0)", created: 100 - $0) }
    drawer.show(page, labels: ["Sites"])
    guard let content = drawer.contentView else { throw Failure("Missing drawer content") }
    content.layoutSubtreeIfNeeded()
    func descendants(_ view: NSView) -> [NSView] { [view] + view.subviews.flatMap(descendants) }
    func cards() -> [Card] { descendants(content).compactMap { $0 as? Card } }
    try expect(cards().count == 8)
    try expect(cards()[0].frame.width == 222 && cards()[0].frame.height == 158)
    try expect(!cards()[0].visibleRect.isEmpty)
    try expect(cards().last?.visibleRect.isEmpty == true)
    if let bitmap = content.bitmapImageRepForCachingDisplay(in: content.bounds) {
        content.cacheDisplay(in: content.bounds, to: bitmap)
        try bitmap.representation(using: .png, properties: [:])?.write(to: workspace.appending(path: "drawer.png"))
    }

    // A transfer notice stays separate from history and follows only its own save.
    let old = ClipboardWatcher.Transfer(), latest = ClipboardWatcher.Transfer()
    app.captureChanged(.pending(old))
    app.captureChanged(.pending(latest))
    app.captureChanged(.cancelled(old))
    app.dismissTransferFailure()
    drawer.updateTransfer()
    content.layoutSubtreeIfNeeded()
    func visibleNotice() -> Bool {
        content.layoutSubtreeIfNeeded()
        return descendants(content).compactMap { $0 as? NSTextField }.contains {
            $0.stringValue == app.transferNotice && !$0.isHiddenOrHasHiddenAncestor &&
                $0.visibleRect.width >= $0.intrinsicContentSize.width
        }
    }
    try expect(app.transferPending && drawer.frame.height > 324 && visibleNotice())
    try expect(app.profile.preferences.captureEvents.isEmpty)
    try expect(cards().count == page.count && drawer.clip(numbered: 1)?.string("id") == "c1")
    app.captureChanged(.skipped(.remoteUnavailable, latest))
    drawer.updateTransfer()
    try expect(!app.transferPending && app.transferNotice != nil && visibleNotice())
    try expect(drawer.frame.height > 324 && drawer.clip(numbered: 1)?.string("id") == "c1")
    app.dismissTransferFailure()
    drawer.updateTransfer()
    try expect(drawer.frame.height == 324 && app.transferNotice == nil)
    let prior = app.profile.preferences.captureEvents.count
    app.captureChanged(.pending(old))
    app.captureChanged(.interrupted(old))
    try expect(!app.transferPending && app.transferNotice != nil && app.profile.preferences.captureEvents.count == prior)
    app.dismissTransferFailure()
    app.captureChanged(.missedDuringLock)
    try expect(app.transferNotice != nil && app.profile.preferences.captureEvents.count == prior)
    app.captureChanged(.cleanupFailed(true))
    try expect(app.problems.entries[.cleanup] != nil)
    app.captureChanged(.cleanupFailed(false))
    try expect(app.problems.entries[.cleanup] == nil)
    for _ in 0..<33 {
        app.captureChanged(.skipped(.unreadable))
    }
    app.captureChanged(.pending(latest))
    app.captured(.failure(CoreError(.invalid, "private fixture")), transfer: latest)
    let diagnostics = app.profile.preferences.captureEvents
    try expect(diagnostics.count == 32 && diagnostics.last?.string("code") == "save.invalid")
    try expect(diagnostics.last?["time"] is Date && diagnostics.last?["elapsedMs"] != nil)
    try expect(!String(describing: diagnostics).contains("private fixture") && app.transferNotice != nil)
    app.captureChanged(.pending(old))
    app.captured(.success(["class": "ordinary"]), transfer: old)
    try expect(!app.transferPending && app.transferNotice == nil)

    // The selection follows the clip when the list changes; ⌘N is the number on the card.
    func press(_ keyCode: UInt16) throws {
        guard let event = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: [], timestamp: 0,
                                           windowNumber: drawer.windowNumber, context: nil, characters: "",
                                           charactersIgnoringModifiers: "", isARepeat: false, keyCode: keyCode)
        else { throw Failure("Cannot make a key event") }
        drawer.sendEvent(event)
    }
    func selection() -> String? { cards().first { $0.selected }?.clip.string("id") }
    try expect(selection() == "c1")
    try press(124)
    try expect(selection() == "c2")
    drawer.show([clip("new", created: 200)] + page, labels: [])
    try expect(selection() == "c2" && drawer.clip(numbered: 2)?.string("id") == "c1")
    // When the selected clip is gone, the one now in its place is selected.
    drawer.show(page.filter { $0.string("id") != "c2" }, labels: [])
    try expect(selection() == "c4")

    // A possible secret is masked until the user shows it.
    drawer.show([clip("secret", created: 300, possibleSecret: true)] + page, labels: [])
    guard let masked = cards().first, masked.masked,
          let click = NSEvent.mouseEvent(with: .rightMouseDown, location: .zero, modifierFlags: [], timestamp: 0,
                                         windowNumber: drawer.windowNumber, context: nil, eventNumber: 0, clickCount: 1, pressure: 1)
    else { throw Failure("Missing masked card") }
    try expect(masked.accessibilityLabel()?.contains("Clip secret") == false)
    func actions() throws -> NSMenu {
        guard let menu = masked.menu(for: click) else { throw Failure("Missing actions") }
        return menu
    }
    try expect(Set(try actions().items.map(\.title)).isSuperset(of: ["Paste", "Show", "Not a secret…", "Move to Vault"]))
    let menu = try actions()
    menu.performActionForItem(at: menu.indexOfItem(withTitle: "Show"))
    try expect(masked.revealed && masked.accessibilityLabel()?.contains("Clip secret") == true)
    try expect(try actions().indexOfItem(withTitle: "Hide") >= 0)

    // Items above the loaded top arrived later; the top copied again moves nothing.
    let top = PageTop(page)
    try expect(top.arrivals(in: page) == 0)
    try expect(top.arrivals(in: [clip("a", created: 120), clip("b", created: 99)] + page) == 2)
    try expect(top.arrivals(in: [clip("c1", created: 150)] + page.dropFirst()) == 0)
    try expect(top.arrivals(in: [clip("c5", created: 150)] + page.filter { $0.string("id") != "c5" }) == 1)
    try expect(PageTop([]).arrivals(in: page) == 8)

    // While a sync catch-up runs, the loading row sits before the first clip it
    // may still bring. It is not a card: arrows skip it and ⌘-numbers ignore it.
    drawer.show(page, labels: [], loading: .init(until: 96))
    func strip() -> [NSView] { (cards().first?.superview as? NSStackView)?.arrangedSubviews ?? [] }
    func loadingRow() -> Int? { strip().firstIndex { ($0 as? NSTextField)?.stringValue == LoadingRow.text } }
    try expect(loadingRow() == 3 && strip().count == page.count + 1)
    try expect(cards().map(\.number) == (1...8).map { Optional($0) })
    for _ in page { try press(123) }
    try expect(selection() == "c1")
    for _ in 0..<3 { try press(124) }
    try expect(selection() == "c4" && drawer.clip(numbered: 4)?.string("id") == "c4")
    // Before anything of the gap has arrived, an empty list is still loading rather than empty.
    drawer.show([], labels: [], loading: .init(until: nil))
    let texts = descendants(content).compactMap { ($0 as? NSTextField)?.stringValue }
    try expect(texts.contains(LoadingRow.text) && !texts.contains("No items here"))
    // The catch-up ended while this page was read: its last clips may be missing, so the row stays
    // until a later read brings them.
    app.cloud.synced(.success(["more": false, "problems": [], "quarantined": 0]))
    drawer.show(page, labels: [], loading: .init(until: 96))
    try expect(app.cloud.loading == nil && loadingRow() == 3)
    drawer.show(page, labels: [])
    try expect(loadingRow() == nil && strip().count == page.count && selection() == "c4")

    drawer.hide()
    try expect(cards().isEmpty)
    try expect(app.settings.frame.height < 760)
}

if CommandLine.arguments.count == 3 {
    // One startup scenario in a process of its own (see verifyIsolatedStartups).
    do {
        try runStartupScenario(CommandLine.arguments[2], URL(fileURLWithPath: CommandLine.arguments[1]))
        exit(0)
    } catch {
        print("Startup scenario \(CommandLine.arguments[2]): \(error.localizedDescription)")
        exit(1)
    }
}

do {
    try verifyKeySetup()
    try verifyLockedStartup()
    try verifyProblems()
    try verifyProbeProfile(URL(fileURLWithPath: CommandLine.arguments[1]))
    try verifyIdentity()
    try verifySyncReport()
    try verifyDevices()
    try verifyPairing()
    try verifyDrawerModel()
    try verifyVaultSession()
    try verifyDeletions()
    try verifyShortcutsAndLogin()
    try verify(workspace: URL(fileURLWithPath: CommandLine.arguments[1]))
    print("Synthetic startup, probe profile, problems, sync replies and core calls, Pesty, SQLCipher, vault, IPC restrictions, thumbnails, drawer, keyboard, vault session, archive, shortcut, login item, command line tool and Settings checks passed.")
} catch {
    print(error.localizedDescription)
    exit(1)
}

func verifyPestyConflicts(_ workspace: URL) throws {
    let source = workspace.appending(path: "import-conflicts")
    try FileManager.default.createDirectory(at: source, withIntermediateDirectories: false)
    func clip(_ id: String, time: Double = 123) -> JSON {
        ["id": id, "type": "text", "text": "example", "createdAt": time]
    }
    let history = [clip("pinned"), clip("conflict"), clip("broken"), clip("huge", time: 1e20), clip("plain")]
    let boards: [JSON] = [
        ["name": "First", "items": [clip("conflict"), ["id": "broken"]]],
        ["name": "Second", "items": [clip("conflict")]],
        ["name": String(repeating: "x", count: 129), "items": [clip("pinned")]]
    ]
    let store = source.appending(path: "store.json")
    let original = try JSONSerialization.data(withJSONObject: ["history": history, "pinboards": boards])
    try original.write(to: store)
    var kept: [String] = []
    let result = try Pesty.migrate(from: source, denied: [], ocr: { _ in throw Failure("No images") }) { item in
        if item.string("label").utf8.count > 128 { throw CoreError(.invalid, "Invalid label") }
        kept.append(item.string("importId"))
        return ["class": "ordinary"]
    }
    try expect(kept == ["pesty:plain"] && result.saved == 1 && result.failed >= 4)
    try expect(try Data(contentsOf: store) == original)
}
