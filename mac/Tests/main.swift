import AppKit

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
    try Core.call(["op": "open", "key": key, "publicKey": pair.required("publicKey"),
                   "device": "Test", "db": database.path, "blobs": workspace.appending(path: "images").path])
    func migrate() throws -> Pesty.Summary {
        try Pesty.migrate(from: workspace, denied: ["excluded"], ocr: { _ in throw Failure("Unexpected OCR") }, capture: Core.call)
    }
    let first = try migrate()
    try expect(first.saved == 1 && first.ignored == 2 && first.failed == 1)
    let second = try migrate()
    try expect(second.saved == 0 && second.ignored == 3 && second.failed == 1)
    try expect(Data(contentsOf: store) == original)
    guard let items = try Core.call(["op": "list", "board": "Sites"])["items"] as? [JSON], let clip = items.first else {
        throw Failure("Missing import")
    }
    try expect(items.count == 1 && clip.string("kind") == "url" && clip["pinned"] as? Bool == true)
    try expect(!Data(contentsOf: database).starts(with: "SQLite format".utf8))
    let generated = try Core.call(["op": "generate", "length": 24])
    let vault = try Core.call(["op": "vault", "privateKey": pair.required("privateKey")])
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
