import CoreGraphics
import Foundation

/// A failure reported by the core. Branch on `code`; show `message` to
/// people (the core never puts clip content or file paths in it). Codes
/// mirror docs/bridge.md; one this build does not know counts as `error`.
struct CoreError: LocalizedError, Equatable {
    enum Code: String, Sendable {
        case error, invalid, refused, expired, busy, offline, unauthorized
        case tooLarge = "too_large", notFound = "not_found", rateLimited = "rate_limited"
        case accountMismatch = "account_mismatch", invalidPairing = "invalid_pairing"
        case storageUnavailable = "storage_unavailable", vaultUnavailable = "vault_unavailable"
        case newerSchema = "newer_schema"
    }
    let code: Code
    let message: String
    var errorDescription: String? { message }

    /// The failure in a reply, or nil when it succeeded.
    init?(reply: Data) throws {
        struct Status: Decodable {
            let ok: Bool
            let error: String?
            let code: String?
        }
        let status = try JSONDecoder().decode(Status.self, from: reply)
        guard !status.ok else { return nil }
        self.init(code: Code(rawValue: status.code ?? "") ?? .error,
                  message: status.error ?? "Draupnir's core could not complete the request.")
    }

    init(code: Code, message: String) {
        self.code = code
        self.message = message
    }
}

/// A degraded condition a reply reports. Shown until a later reply of the
/// same operation no longer contains it.
struct CoreProblem: Decodable, Hashable, Sendable {
    let code: String
    let message: String
}

/// The native bridge: one JSON request, one JSON reply. The core serializes
/// calls itself, so any thread may call. Request and reply buffers are
/// overwritten after use, since they can hold clip content and credentials.
enum Bridge {
    struct Empty: Decodable {}

    @discardableResult
    static func call<Reply: Decodable>(_ op: String, _ fields: [String: Any] = [:],
                                       as _: Reply.Type = Empty.self) throws -> Reply {
        var request = fields
        request["op"] = op
        var data = try JSONSerialization.data(withJSONObject: request)
        defer { data.resetBytes(in: data.indices) }
        data.append(0)
        let response = data.withUnsafeBytes { draupnir_call($0.baseAddress!.assumingMemoryBound(to: CChar.self)) }
        guard let response else { throw Problem("Draupnir's core is unavailable.") }
        var reply = Data(bytes: response, count: strlen(response))
        draupnir_free(response)
        defer { reply.resetBytes(in: reply.indices) }
        if let failure = try CoreError(reply: reply) { throw failure }
        return try JSONDecoder().decode(Reply.self, from: reply)
    }
}

struct Clip: Decodable, Identifiable, Sendable {
    let id, kind, text, device, source, label, agent, purpose: String
    let created: Int64
    let pinned, remote: Bool
    /// A possible secret: kept on this device only, never synced, shown masked.
    let isPrivate: Bool
    /// A stored preview exists.
    let hasThumbnail: Bool
    /// The full content, only in `get` replies.
    let data: Data?

    private enum CodingKeys: String, CodingKey {
        case id, kind, text, device, source, label, agent, purpose, created, pinned, remote, data
        case isPrivate = "private", hasThumbnail = "thumb"
    }

    static let imageKinds: Set = ["png", "webp", "jpeg"]
    var isImage: Bool { Self.imageKinds.contains(kind) }

    /// What a private clip shows instead of its content. Previews stop at 512
    /// characters, so a longer clip is described as such.
    var masked: String {
        if isImage { return "•••••• · Image · Possible secret" }
        let count = text.count < 512 ? "\(text.count)" : "512+"
        return "•••••• · \(count) characters · Possible secret"
    }
}

extension Array where Element == Clip {
    /// The next page after these clips. When its anchor was deleted meanwhile
    /// the core repeats some clips; they are dropped.
    func appending(page: [Clip]) -> [Clip] {
        var seen = Set(map(\.id))
        return self + page.filter { seen.insert($0.id).inserted }
    }
}

struct ImportReport: Sendable {
    /// Shares now in ordinary history.
    var saved = 0
    /// Shares kept on this device only as possible secrets.
    var kept = 0
    var failed: [URL] = []
    var reason: String?
    /// Incomplete shares that could not be cleaned up.
    var cleanup: String?
}

struct Device: Decodable, Identifiable, Sendable {
    let id: String
    let label: String?
    let created: Int64?
    let lastSeen: Int64?
    let current: Bool
}

struct SyncReply: Decodable, Sendable {
    let more: Bool
    let problems: [CoreProblem]
    let retryAfter: Int?
}

struct MaintainReply: Decodable, Sendable {
    let problems: [CoreProblem]
    let more: Bool
}

/// History on this device. Database calls are serialized here; image work
/// and network calls run outside this actor so they never hold up history.
actor Core {
    static let pageSize = 50
    private static let enabledKey = "CloudSyncEnabled"
    static var syncEnabled: Bool { UserDefaults.standard.bool(forKey: enabledKey) }
    private var opened = false
    private var importing: Task<ImportReport, Error>?

    /// Open history in the app's container. Returns the problems the core
    /// reports, such as attachments it cannot read yet.
    func open() throws -> [CoreProblem] {
        if opened { return [] }
        let directory = try Storage.folder(.applicationSupportDirectory, name: "Draupnir")
        let empty = try FileManager.default.contentsOfDirectory(atPath: directory.path).isEmpty
        let key = try Secret.history.key(create: empty)
        return try open(directory: directory, key: key)
    }

    /// iOS has no Sensitive Vault, so the core reports it unavailable and
    /// keeps possible secrets as private clips.
    func open(directory: URL, key: Data) throws -> [CoreProblem] {
        struct Opened: Decodable { let problems: [CoreProblem]? }
        let reply = try Bridge.call("open", [
            "db": directory.appending(path: "history.db").path,
            "blobs": directory.appending(path: "Images").path,
            "key": key.base64EncodedString(), "device": "iOS"
        ], as: Opened.self)
        opened = true
        return reply.problems ?? []
    }

    /// One keyset page, newest first, older than `last`.
    func page(query: String, board: String, after last: Clip?, limit: Int = pageSize) throws -> [Clip] {
        struct Page: Decodable { let items: [Clip] }
        var fields: [String: Any] = ["query": query, "board": board, "limit": limit]
        if let last { fields["before"] = ["created": last.created, "id": last.id] }
        return try Bridge.call("list", fields, as: Page.self).items
    }

    /// The newest `count` clips, so a reload keeps every page already shown.
    func reload(query: String, board: String, count: Int) throws -> [Clip] {
        var clips: [Clip] = []
        var anchor: Clip?
        while clips.count < count {
            let limit = Swift.min(200, count - clips.count)
            let page = try self.page(query: query, board: board, after: anchor, limit: limit)
            clips = clips.appending(page: page)
            guard page.count == limit, let last = page.last else { break }
            anchor = last
        }
        return clips
    }

    func labels() throws -> [String] {
        struct Boards: Decodable { let labels: [String] }
        return try Bridge.call("boards", as: Boards.self).labels
    }

    func item(_ id: String, mode: String) throws -> Clip {
        struct Fetched: Decodable { let item: Clip }
        return try Bridge.call("get", ["id": id, "mode": mode], as: Fetched.self).item
    }

    func edit(_ id: String, pinned: Bool, label: String) throws {
        try Bridge.call("edit", ["id": id, "pinned": pinned, "label": label])
    }

    /// Returns attachment files that cannot be removed yet.
    func delete(_ id: String) throws -> [CoreProblem] {
        struct Deleted: Decodable { let problems: [CoreProblem] }
        return try Bridge.call("delete", ["id": id], as: Deleted.self).problems
    }

    /// "Not a secret": the private clip becomes ordinary history and syncs.
    func declassify(_ id: String) throws {
        try Bridge.call("declassify", ["id": id])
    }

    /// One bounded batch of expiry and cleanup. Call again soon while `more`.
    func maintain() throws -> MaintainReply {
        try Bridge.call("maintain", ["syncEnabled": Self.syncEnabled], as: MaintainReply.self)
    }

    func drain() async throws -> ImportReport {
        try await drain(Storage.outbox(initialize: true))
    }

    /// Import every completed share. One import runs at a time; a second
    /// caller waits for it. Decryption, image conversion and text recognition
    /// run off this actor.
    func drain(_ outbox: Outbox) async throws -> ImportReport {
        if let importing { return try await importing.value }
        let task = Task.detached(priority: .userInitiated) { try Self.importShares(outbox) }
        importing = task
        defer { importing = nil }
        return try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
    }

    /// Possible secrets become private clips, so every share that can be
    /// read leaves the outbox. That includes shares an earlier version kept
    /// back as potentially sensitive. A share that fails stays for retry.
    private static func importShares(_ outbox: Outbox) throws -> ImportReport {
        var report = ImportReport()
        do { try outbox.removeStalePartials() }
        catch { report.cleanup = Outbox.describe(error) }
        for url in try outbox.entries() {
            try Task.checkCancellation()
            do {
                let captured = try autoreleasepool { try capture(outbox, url) }
                if captured == "ordinary" { report.saved += 1 } else { report.kept += 1 }
                try FileManager.default.removeItem(at: url)
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                report.failed.append(url)
                // System errors can name file paths; only Draupnir's own messages are shown.
                report.reason = (error as? CoreError)?.message ?? (error as? Problem)?.message
                    ?? "Could not read or finish an encrypted share."
            }
        }
        return report
    }

    /// Capture one share; returns its class.
    private static func capture(_ outbox: Outbox, _ url: URL) throws -> String {
        struct Captured: Decodable { let `class`: String }
        let (header, bytes) = try outbox.read(url)
        var fields: [String: Any] = [
            "source": header.source.rawValue, "created": header.created,
            "importId": "ios/" + url.lastPathComponent
        ]
        if header.kind == .image {
            fields.merge(try ImageCapture.prepare(bytes).fields) { _, new in new }
        } else {
            guard let text = String(data: bytes, encoding: .utf8) else { throw Problem("Invalid text encoding.") }
            fields["text"] = text
            fields["kind"] = header.kind.rawValue
        }
        try Task.checkCancellation()
        return try Bridge.call("capture", fields, as: Captured.self).class
    }

    // MARK: Sync

    private func connection() throws -> Connection? {
        guard let bytes = try Secret.pairing.read() else { return nil }
        return try JSONDecoder().decode(Connection.self, from: bytes)
    }

    func account() throws -> Account? {
        guard let saved = try connection() else { return nil }
        return Account(endpoint: try Pairing(saved.config).endpoint, deviceID: saved.deviceID,
                       enabled: Self.syncEnabled)
    }

    func setEnabled(_ enabled: Bool) { UserDefaults.standard.set(enabled, forKey: Self.enabledKey) }

    /// Join with a pairing code and keep the configuration the core returns.
    func join(_ pairing: Pairing) async throws {
        struct Joined: Decodable { let config: String; let deviceId: String }
        guard try connection() == nil else { throw Problem("Forget the current pairing on this device first.") }
        let joined = try await Self.network { try Bridge.call("join", ["config": pairing.config], as: Joined.self) }
        do {
            try Secret.pairing.create(JSONEncoder().encode(Connection(config: joined.config, deviceID: joined.deviceId)))
        } catch {
            // Without its credential this device cannot use the account the
            // core just bound, so unbind it again; pairing can be retried.
            try Bridge.call("forgetAccount")
            throw error
        }
        setEnabled(true)
    }

    func devices() async throws -> [Device] {
        struct Devices: Decodable { let items: [Device] }
        let config = try paired().config
        return try await Self.network { try Bridge.call("devices", ["config": config], as: Devices.self).items }
    }

    /// Revoke a device on the relay. Revoking this one also forgets the
    /// account locally, so its stored credentials go too. Sync pauses while
    /// this device's revocation runs and resumes if it fails.
    func revoke(_ device: String) async throws {
        let saved = try paired()
        let current = device.lowercased() == saved.deviceID.lowercased()
        let enabled = Self.syncEnabled
        if current { setEnabled(false) }
        do {
            try await Self.network { try Bridge.call("revoke", ["config": saved.config, "deviceId": device]) }
        } catch {
            setEnabled(enabled)
            throw error
        }
        if current { try Secret.pairing.forget() }
    }

    /// Forget the pairing on this device only. Its credential stays valid on
    /// the relay until another device revokes it. Local history stays.
    func forget() throws {
        let enabled = Self.syncEnabled
        setEnabled(false)
        do { try Bridge.call("forgetAccount") }
        catch {
            setEnabled(enabled)
            throw error
        }
        try Secret.pairing.forget()
    }

    func sync() async throws -> SyncReply {
        try Task.checkCancellation()
        guard Self.syncEnabled else { throw Problem("Sync is turned off.") }
        let config = try paired().config
        return try await Task.detached(priority: .utility) {
            try Bridge.call("sync", ["config": config], as: SyncReply.self)
        }.value
    }

    private func paired() throws -> Connection {
        guard let saved = try connection() else { throw Problem("This device is not paired.") }
        return saved
    }

    /// Blocking relay requests run outside the actor.
    @discardableResult
    private static func network<T: Sendable>(_ work: @escaping @Sendable () throws -> T) async throws -> T {
        try await Task.detached(priority: .userInitiated) { try work() }.value
    }
}
