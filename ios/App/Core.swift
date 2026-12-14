import CoreGraphics
import Foundation

struct Clip: Decodable, Identifiable, Sendable {
    let id, kind, text, device, source, label, agent, purpose: String
    let created: Int64
    let pinned, remote: Bool
    let data: Data?

    var isImage: Bool { kind == "png" || kind == "webp" }
}

struct FlaggedShare: Identifiable, Sendable {
    let id: URL
    let header: Outbox.Header
}

struct ImportReport: Sendable {
    var saved = 0
    var flagged: [FlaggedShare] = []
    var failed: [URL] = []
    var reason: String?
}

/// Serialize database work and OCR off the main actor. Rust's sync mutex
/// is independent so network waits need not block local history actions.
actor Core {
    private var opened = false
    private static let enabledKey = "CloudSyncEnabled"
    static var syncEnabled: Bool { UserDefaults.standard.bool(forKey: enabledKey) }
    private struct Reply: Decodable, Sendable {
        let ok: Bool
        let items: [Clip]?
        let item: Clip?
        let labels: [String]?
        let deviceId, warning: String?
        let more, sensitive, ignored: Bool?
    }

    private nonisolated func call(_ op: String, _ fields: [String: Any] = [:]) throws -> Reply {
        var request = fields
        request["op"] = op
        let json = String(decoding: try JSONSerialization.data(withJSONObject: request), as: UTF8.self)
        guard let response = json.withCString({ draupnir_call($0) }) else { throw Problem("Core unavailable.") }
        defer { draupnir_free(response) }
        let result = try JSONDecoder().decode(Reply.self, from: Data(bytes: response, count: strlen(response)))
        guard result.ok else {
            // Do not surface arbitrary response bodies, paths or secret material.
            throw Problem("Draupnir could not complete “\(op)”.")
        }
        return result
    }

    func open() throws {
        if opened { return }
        let directory = try Storage.folder(.applicationSupportDirectory, name: "Draupnir")
        let empty = try FileManager.default.contentsOfDirectory(atPath: directory.path).isEmpty
        let key = try Secret.history.key(create: empty)
        try open(directory: directory, key: key)
    }

    func open(directory: URL, key: Data) throws {
        _ = try call("open", [
            "db": directory.appending(path: "history.db").path,
            "blobs": directory.appending(path: "Images").path,
            "key": key.base64EncodedString(), "device": "iOS"
        ])
        opened = true
    }

    func list(query: String, board: String, offset: Int) throws -> ([Clip], [String]) {
        let page = try call("list", ["query": query, "board": board, "offset": offset, "limit": 50])
        guard let items = page.items, let labels = try call("boards").labels
        else { throw Problem("Could not read history.") }
        return (items, labels)
    }

    func item(_ id: String, mode: String) throws -> Clip {
        guard let item = try call("get", ["id": id, "mode": mode]).item
        else { throw Problem("Item no longer available.") }
        return item
    }

    // Keep the full attachment and ImageIO temporaries inside the serial core.
    func thumbnail(_ id: String) throws -> CGImage {
        try Task.checkCancellation()
        return try autoreleasepool {
            let clip: Clip
            do { clip = try item(id, mode: "original") }
            catch { throw Problem("Couldn’t load the stored image.") }
            guard clip.isImage, let data = clip.data else { throw Problem("This clip contains no image.") }
            try Task.checkCancellation()
            return try ImageCapture.thumbnail(data)
        }
    }

    func edit(_ id: String, pinned: Bool, label: String) throws {
        _ = try call("edit", ["id": id, "pinned": pinned, "label": label])
    }

    func delete(_ id: String) throws {
        _ = try call("delete", ["id": id])
    }

    func maintain() throws -> String? { try call("maintain").warning }

    func drain() throws -> ImportReport {
        try drain(Storage.outbox(initialize: true))
    }

    func drain(_ outbox: Outbox) throws -> ImportReport {
        var report = ImportReport()
        for url in try outbox.entries() {
            try Task.checkCancellation()
            do {
                let (header, result) = try autoreleasepool {
                    let (header, bytes) = try outbox.read(url)
                    var fields: [String: Any] = [
                        "source": header.source.rawValue, "created": header.created,
                        "importId": "ios/" + url.lastPathComponent
                    ]
                    if header.kind == .image {
                        fields.merge(try ImageCapture.fields(bytes)) { _, new in new }
                    } else {
                        guard let text = String(data: bytes, encoding: .utf8) else { throw Problem("Invalid text encoding.") }
                        fields["text"] = text
                        fields["kind"] = header.kind.rawValue
                    }
                    try Task.checkCancellation()
                    return (header, try call("capture", fields))
                }
                if result.sensitive == true {
                    report.flagged.append(FlaggedShare(id: url, header: header))
                    continue
                }
                if result.ignored != true { report.saved += 1 }
                try FileManager.default.removeItem(at: url)
            } catch is CancellationError { throw CancellationError() }
            catch {
                report.failed.append(url)
                report.reason = (error as? Problem)?.message ?? "Could not read or finish an encrypted share."
            }
        }
        return report
    }

    private func connection() throws -> Connection? {
        guard let bytes = try Secret.pairing.read() else { return nil }
        return try JSONDecoder().decode(Connection.self, from: bytes)
    }

    func account() throws -> Account? {
        guard let saved = try connection() else { return nil }
        return Account(endpoint: try Pairing(saved.config).endpoint, deviceID: saved.deviceID,
                       enabled: Self.syncEnabled)
    }

    func join(_ pairing: Pairing) throws {
        guard try connection() == nil else { throw Problem("Disconnect this device first.") }
        guard let id = try call("join", ["config": pairing.config]).deviceId
        else { throw Problem("The Worker did not confirm this device.") }
        let saved = Connection(config: pairing.config, deviceID: id)
        try Secret.pairing.create(JSONEncoder().encode(saved))
        setEnabled(true)
    }

    func setEnabled(_ enabled: Bool) { UserDefaults.standard.set(enabled, forKey: Self.enabledKey) }

    func revoke() throws {
        guard let saved = try connection() else { throw Problem("No paired device.") }
        setEnabled(false)
        _ = try call("revoke", ["config": saved.config, "deviceId": saved.deviceID])
        try Secret.pairing.forget()
    }

    func sync() async throws -> (more: Bool, warning: String?) {
        try Task.checkCancellation()
        guard Self.syncEnabled, let saved = try connection()
        else { throw Problem("Cloud sync is disabled.") }
        let result = try await Task.detached(priority: .utility) {
            try self.call("sync", ["config": saved.config])
        }.value
        return (result.more == true, result.warning)
    }
}
