import AppKit

func expect(_ condition: Bool, line: Int = #line) throws {
    guard condition else { throw Failure("Check failed at line \(line)") }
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
    try verify(workspace: URL(fileURLWithPath: CommandLine.arguments[1]))
    print("Synthetic Pesty, SQLCipher, vault, IPC restrictions and drawer checks passed.")
} catch {
    print(error.localizedDescription)
    exit(1)
}
