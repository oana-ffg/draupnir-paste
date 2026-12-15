import AppKit
import CryptoKit
import LocalAuthentication

func expect(_ condition: Bool, line: Int = #line) throws {
    guard condition else { throw Failure("Check failed at line \(line)") }
}

func verifyKeySetup() throws {
    var fresh: [Keychain.Account: String] = [:]
    let created = try Core.startupKeys(databaseExists: false, read: { fresh[$0] }, add: {
        fresh[$0] = $1
    })
    try expect(fresh.count == 3 && fresh[.history] == created.0 && fresh[.vaultPublic] == created.1)
    try expect(Data(base64Encoded: created.0)?.count == 32)
    let pair = try Core.call(["op": "keypair"])
    let original = try pair.required("privateKey")
    let expected = try pair.required("publicKey")
    for interruptedAfter in [Keychain.Account.vaultPrivate, .vaultPublic] {
        var entries: [Keychain.Account: String] = [.vaultPrivate: original]
        if interruptedAfter == .vaultPublic { entries[.vaultPublic] = expected }
        func add(_ account: Keychain.Account, _ value: String) throws {
            try expect(entries[account] == nil)
            entries[account] = value
        }
        do {
            _ = try Core.startupKeys(databaseExists: true, read: { entries[$0] }, add: add)
            throw Failure("Accepted incomplete keys for existing storage")
        } catch let failure as Failure where failure.errorDescription?.contains("Missing keys") == true {}
        try expect(entries[.history] == nil)
        let first = try Core.startupKeys(databaseExists: false, read: { entries[$0] }, add: add)
        try expect(first.1 == expected && entries[.vaultPrivate] == original)
        let next = try Core.startupKeys(databaseExists: true, read: {
            try expect($0 != .vaultPrivate)
            return entries[$0]
        }, add: add)
        try expect(first == next)
    }
}

// Exercise Rust encapsulation and the Swift binary-key bridge on physical
// Macs as well as CI machines where only the software KEM is available.
@available(macOS 26, *)
func testRecipient() throws -> (Data, (Data) throws -> SymmetricKey) {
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
        return (key.publicKey.rawRepresentation, { try key.decapsulate($0) })
    }
    let key = try MLKEM768.PrivateKey.generate()
    return (key.publicKey.rawRepresentation, { try key.decapsulate($0) })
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
    let pair = try Core.call(["op": "keypair"])
    let key = try Core.call(["op": "keypair"]).required("privateKey")
    let database = workspace.appending(path: "test.db")
    var open: JSON = ["op": "open", "key": key, "publicKey": try pair.required("publicKey"),
                      "device": "Test", "db": database.path, "blobs": workspace.appending(path: "images").path]
    var decapsulate: ((Data) throws -> SymmetricKey)?
    if #available(macOS 26, *) {
        let (recipient, unlock) = try testRecipient()
        open["vaultMLKEM768"] = recipient.base64EncodedString()
        decapsulate = unlock
    }
    try Core.call(open)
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
    let encoded = Data(try pair.required("privateKey").utf8)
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
    try verify(workspace: URL(fileURLWithPath: CommandLine.arguments[1]))
    print("Synthetic Pesty, SQLCipher, vault, IPC restrictions and drawer checks passed.")
} catch {
    print(error.localizedDescription)
    exit(1)
}
