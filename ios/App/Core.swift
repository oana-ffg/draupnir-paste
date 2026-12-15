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
/// Tests replace `send` to run the app's logic without the Rust core.
struct Bridge: Sendable {
    struct Empty: Decodable {}

    let send: @Sendable (Data) throws -> Data

    static let native = Bridge { request in
        var request = request
        request.append(0)
        defer { request.resetBytes(in: request.indices) }
        let response = request.withUnsafeBytes { draupnir_call($0.baseAddress!.assumingMemoryBound(to: CChar.self)) }
        guard let response else { throw Problem("Draupnir's core is unavailable.") }
        let reply = Data(bytes: response, count: strlen(response))
        draupnir_free(response)
        return reply
    }

    @discardableResult
    func call<Reply: Decodable>(_ op: String, _ fields: [String: Any] = [:],
                                as _: Reply.Type = Empty.self) throws -> Reply {
        var request = fields
        request["op"] = op
        var data = try JSONSerialization.data(withJSONObject: request)
        defer { data.resetBytes(in: data.indices) }
        var reply = try send(data)
        defer { reply.resetBytes(in: reply.indices) }
        if let failure = try CoreError(reply: reply) { throw failure }
        return try JSONDecoder().decode(Reply.self, from: reply)
    }
}

enum Board: Equatable, Sendable {
    case all, pinned, staged, `private`, label(String)

    var filter: [String: String] {
        switch self {
        case .all: ["board": "all"]
        case .pinned: ["board": "pinned"]
        case .staged: ["board": "staged"]
        case .private: ["board": "private"]
        case .label(let name): ["label": name]
        }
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

/// A share still in the outbox, as people see it in Settings.
struct WaitingShare: Identifiable, Hashable, Sendable {
    /// The share's file name without extension; stable while it waits.
    let id: String
    let created: Date?
    let kind: Outbox.Kind?
    let reason: String
}

struct ImportReport: Sendable {
    /// Shares now in ordinary history.
    var saved = 0
    /// Shares kept on this device only, as private clips.
    var kept = 0
    /// Shares that could not be imported; they stay for retry or discard.
    var failed: [WaitingShare] = []
    /// Shares from before a pairing change, or with an unknown pairing:
    /// they wait until someone keeps them as private clips or discards them.
    var held: [WaitingShare] = []
    /// Shares whose import was interrupted twice, for example because iOS
    /// ended Draupnir: they wait for an explicit retry.
    var interrupted: [WaitingShare] = []
    /// Incomplete copies that could not be cleaned up.
    var cleanup: String?
}

/// One `capture` request, built off the Core actor.
struct Capture: Sendable {
    let importId: String
    let source: String
    let created: Int64
    let kind: String
    var text: String?
    var data: Data?
    var thumbnail: Data?
    var ocr: String?
    /// At least private: never synced, shown masked.
    var isPrivate: Bool

    var fields: [String: Any] {
        var fields: [String: Any] = ["importId": importId, "source": source, "created": created, "kind": kind]
        if let text { fields["text"] = text }
        if let data { fields["data"] = data.base64EncodedString() }
        if let thumbnail { fields["thumb"] = thumbnail.base64EncodedString() }
        if let ocr { fields["ocr"] = ocr }
        if isPrivate { fields["private"] = true }
        return fields
    }
}

struct Device: Decodable, Identifiable, Sendable {
    let id: String
    let label: String?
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

/// History on this device. Database calls are serialized here; image work,
/// maintenance and network calls run outside this actor so they never hold
/// up history.
actor Core {
    static let pageSize = 50
    /// Imports interrupted this often wait for an explicit retry.
    static let attemptLimit = 2
    private static let enabledKey = "CloudSyncEnabled"
    private static let attemptsKey = "ImportAttempts"

    let bridge: Bridge
    private let preferences: any Preferences
    private let pairing: any PairingStore
    private let outbox: @Sendable () throws -> Outbox
    private let history: @Sendable () throws -> History
    private let recognize: @Sendable (CGImage) throws -> String
    private var opened = false

    init(bridge: Bridge, preferences: any Preferences, pairing: any PairingStore,
         outbox: @escaping @Sendable () throws -> Outbox,
         history: @escaping @Sendable () throws -> History,
         recognize: @escaping @Sendable (CGImage) throws -> String) {
        self.bridge = bridge
        self.preferences = preferences
        self.pairing = pairing
        self.outbox = outbox
        self.history = history
        self.recognize = recognize
    }

    nonisolated var syncEnabled: Bool { preferences.bool(forKey: Self.enabledKey) }

    /// Open history once per process. Returns the problems the core reports,
    /// such as attachments it cannot read yet, or nil when history was
    /// already open and nothing was checked again. iOS has no Sensitive
    /// Vault, so the core reports it unavailable and keeps possible secrets
    /// as private clips.
    func open() throws -> [CoreProblem]? {
        if opened { return nil }
        let history = try history()
        struct Opened: Decodable { let problems: [CoreProblem]? }
        let reply = try bridge.call("open", [
            "db": history.directory.appending(path: "history.db").path,
            "blobs": history.directory.appending(path: "Images").path,
            "key": history.key.base64EncodedString(), "device": "iOS"
        ], as: Opened.self)
        opened = true
        return reply.problems ?? []
    }

    /// One keyset page, newest first, older than `cursor`.
    func page(query: String, board: Board, after cursor: Clip?, limit: Int = pageSize) throws -> [Clip] {
        struct Page: Decodable { let items: [Clip] }
        var fields: [String: Any] = board.filter
        fields["query"] = query
        fields["limit"] = limit
        if let cursor { fields["before"] = ["created": cursor.created, "id": cursor.id] }
        return try bridge.call("list", fields, as: Page.self).items
    }

    func labels() throws -> [String] {
        struct Boards: Decodable { let labels: [String] }
        return try bridge.call("boards", as: Boards.self).labels
    }

    func item(_ id: String, mode: String) throws -> Clip {
        struct Fetched: Decodable { let item: Clip }
        return try bridge.call("get", ["id": id, "mode": mode], as: Fetched.self).item
    }

    func edit(_ id: String, pinned: Bool, label: String) throws {
        try bridge.call("edit", ["id": id, "pinned": pinned, "label": label])
    }

    /// Returns attachment files that cannot be removed yet.
    func delete(_ id: String) throws -> [CoreProblem] {
        struct Deleted: Decodable { let problems: [CoreProblem] }
        return try bridge.call("delete", ["id": id], as: Deleted.self).problems
    }

    /// "Not a secret": the private clip becomes ordinary history and syncs.
    func declassify(_ id: String) throws {
        try bridge.call("declassify", ["id": id])
    }

    /// One bounded batch of expiry and cleanup; call again soon while `more`.
    /// Its file work runs without the history lock, so it runs off this actor.
    nonisolated func maintain() async throws -> MaintainReply {
        let (bridge, enabled) = (bridge, syncEnabled)
        return try await Task.detached(priority: .utility) {
            try bridge.call("maintain", ["syncEnabled": enabled], as: MaintainReply.self)
        }.value
    }

    // MARK: Import

    private struct Pass {
        let id = UUID()
        /// The last drain request this pass answers.
        let through: Int
        let task: Task<ImportReport, Error>
    }

    private var requested = 0
    private var running: Pass?
    private var finished: (through: Int, result: Result<ImportReport, Error>)?
    private var waiters: Set<UUID> = []
    /// Held shares someone chose to keep as private clips.
    private var approved: Set<String> = []

    /// Import every completed share. A request that arrives while a pass
    /// runs is answered by a later pass, which sees its files; that
    /// follow-up skips shares the previous pass just failed. A waiter that
    /// is cancelled stops waiting, and the pass stops once nobody waits.
    func drain() async throws -> ImportReport {
        requested += 1
        let ticket = requested
        var followUp = false
        while true {
            try Task.checkCancellation()
            if let finished, finished.through >= ticket { return try finished.result.get() }
            if let pass = running {
                let waiter = UUID()
                waiters.insert(waiter)
                let result = await withTaskCancellationHandler {
                    await pass.task.result
                } onCancel: {
                    Task { await self.abandon(waiter) }
                }
                waiters.remove(waiter)
                if running?.id == pass.id {
                    running = nil
                    if case .failure(let error) = result, error is CancellationError {
                        // Abandoned: a later request starts again.
                    } else {
                        finished = (pass.through, result)
                    }
                }
                followUp = true
                continue
            }
            var previous: [WaitingShare] = []
            if followUp, case .success(let report)? = finished?.result { previous = report.failed }
            let task = Task.detached(priority: .userInitiated) { [self] in try await importPass(skipping: previous) }
            running = Pass(through: requested, task: task)
        }
    }

    private func abandon(_ waiter: UUID) {
        waiters.remove(waiter)
        if waiters.isEmpty { running?.task.cancel() }
    }

    /// Keep held shares as private clips, then import.
    func keepAsPrivate(_ ids: Set<String>) async throws -> ImportReport {
        approved.formUnion(ids)
        return try await drain()
    }

    /// Try interrupted or failed shares again, then import.
    func retry(_ ids: Set<String>) async throws -> ImportReport {
        var attempts = try attemptCounts()
        for id in ids { attempts[id] = nil }
        try preferences.encode(attempts, forKey: Self.attemptsKey)
        return try await drain()
    }

    /// Remove exactly these waiting shares.
    func discard(_ ids: Set<String>) throws {
        try outbox().discard(ids)
        var attempts = try attemptCounts()
        for id in ids { attempts[id] = nil }
        try preferences.encode(attempts, forKey: Self.attemptsKey)
        approved.subtract(ids)
    }

    /// Start a pairing change. Shares begun before it are held for review
    /// instead of joining the next account's history. It runs between
    /// captures, which check the generation on this actor.
    func beginPairingChange() throws {
        try outbox().rotateGeneration()
    }

    private nonisolated func importPass(skipping previous: [WaitingShare]) async throws -> ImportReport {
        let outbox = try outbox()
        var report = ImportReport()
        do { try outbox.removeStalePartials() }
        catch { report.cleanup = Outbox.describe(error) }
        let skipped = Dictionary(uniqueKeysWithValues: previous.map { ($0.id, $0) })
        for url in try outbox.entries() {
            try Task.checkCancellation()
            let id = Outbox.id(of: url)
            if let earlier = skipped[id] {
                report.failed.append(earlier)
                continue
            }
            try await importShare(url, id: id, outbox: outbox, into: &report)
        }
        return report
    }

    private nonisolated func importShare(_ url: URL, id: String, outbox: Outbox,
                                         into report: inout ImportReport) async throws {
        func waiting(_ header: Outbox.Header?, _ reason: String) -> WaitingShare {
            WaitingShare(id: id, created: header.map { Date(timeIntervalSince1970: TimeInterval($0.created)) },
                         kind: header?.kind, reason: reason)
        }
        var header: Outbox.Header?
        let attempts = try await attempts(for: id)
        guard attempts < Self.attemptLimit else {
            do { report.interrupted.append(waiting(try outbox.header(url), "Importing this share was interrupted twice.")) }
            catch { report.failed.append(waiting(nil, Self.describe(error))) }
            return
        }
        try await setAttempts(attempts + 1, for: id)
        do {
            let known = try outbox.header(url)
            header = known
            let keep = await approved.contains(id)
            // Format 1 never recorded its verdict, so everything it wrote is
            // at least private. Kept shares were held for review.
            let floor = known.version == nil || keep
            if !floor {
                guard let generation = known.generation else {
                    report.held.append(waiting(known, "Saved while sharing was not fully set up."))
                    return try await setAttempts(nil, for: id)
                }
                guard try generation == outbox.generation() else {
                    report.held.append(waiting(known, "Saved before the sync pairing changed."))
                    return try await setAttempts(nil, for: id)
                }
            }
            let capture = try autoreleasepool { try prepare(url, outbox: outbox, id: id, floor: floor) }
            try Task.checkCancellation()
            switch try await commit(capture, id: id, fence: floor ? nil : known.generation, outbox: outbox) {
            case .held:
                report.held.append(waiting(known, "Saved before the sync pairing changed."))
            case .captured(let captured):
                try FileManager.default.removeItem(at: url)
                if captured == "ordinary" { report.saved += 1 } else { report.kept += 1 }
            }
            try await setAttempts(nil, for: id)
        } catch is CancellationError {
            // Stopped on purpose, not interrupted.
            try await setAttempts(attempts == 0 ? nil : attempts, for: id)
            throw CancellationError()
        } catch {
            report.failed.append(waiting(header, Self.describe(error)))
            try await setAttempts(nil, for: id)
        }
    }

    private nonisolated func prepare(_ url: URL, outbox: Outbox, id: String, floor: Bool) throws -> Capture {
        let (header, bytes) = try outbox.read(url)
        var capture = Capture(importId: "ios/" + url.lastPathComponent, source: header.source.rawValue,
                              created: header.created, kind: header.kind.rawValue, isPrivate: floor)
        if header.kind == .image {
            let prepared = try ImageCapture.prepare(bytes, recognize: recognize)
            capture = Capture(importId: capture.importId, source: capture.source, created: capture.created,
                              kind: prepared.kind, data: prepared.data, thumbnail: prepared.thumbnail,
                              ocr: prepared.text, isPrivate: floor || prepared.text == nil)
        } else {
            guard let text = String(data: bytes, encoding: .utf8) else { throw Problem("Invalid text encoding.") }
            capture.text = text
        }
        return capture
    }

    private enum Committed {
        case held
        case captured(String)
    }

    /// The generation check and the capture form one step on this actor, so
    /// a pairing change cannot fall between them.
    private func commit(_ capture: Capture, id: String, fence: String?, outbox: Outbox) throws -> Committed {
        if let fence, try fence != outbox.generation() { return .held }
        struct Captured: Decodable { let `class`: String }
        let captured = try bridge.call("capture", capture.fields, as: Captured.self).class
        approved.remove(id)
        return .captured(captured)
    }

    private func attemptCounts() throws -> [String: Int] {
        try preferences.decoded([String: Int].self, forKey: Self.attemptsKey) ?? [:]
    }

    private func attempts(for id: String) throws -> Int {
        try attemptCounts()[id] ?? 0
    }

    /// Recorded before each import, so an import that never returns (iOS
    /// ended Draupnir) counts the next time.
    private func setAttempts(_ count: Int?, for id: String) throws {
        var attempts = try attemptCounts()
        attempts[id] = count
        try preferences.encode(attempts, forKey: Self.attemptsKey)
    }

    /// A message for people. Only the core's and Draupnir's own messages are
    /// shown; system errors can name file paths.
    static func describe(_ error: Error) -> String {
        (error as? CoreError)?.message ?? (error as? Problem)?.message ?? "Could not read or finish an encrypted share."
    }

    // MARK: Sync

    private func connection() throws -> Connection? {
        guard let bytes = try pairing.read() else { return nil }
        return try JSONDecoder().decode(Connection.self, from: bytes)
    }

    func account() throws -> Account? {
        guard let saved = try connection() else { return nil }
        return Account(endpoint: try Pairing(saved.config).endpoint, deviceID: saved.deviceID,
                       enabled: syncEnabled)
    }

    func setEnabled(_ enabled: Bool) { preferences.set(enabled, forKey: Self.enabledKey) }

    /// Join with a pairing code and keep the configuration the core returns.
    func join(_ pairing: Pairing) async throws {
        struct Joined: Decodable { let config: String; let deviceId: String }
        guard try connection() == nil else { throw Problem("Forget the current pairing on this device first.") }
        try beginPairingChange()
        let bridge = bridge
        let joined = try await Self.network { try bridge.call("join", ["config": pairing.config], as: Joined.self) }
        do {
            try self.pairing.save(JSONEncoder().encode(Connection(config: joined.config, deviceID: joined.deviceId)))
        } catch {
            // Without its credential this device cannot use the account the
            // core just bound, so unbind it again; pairing can be retried.
            try bridge.call("forgetAccount")
            throw error
        }
        setEnabled(true)
    }

    func devices() async throws -> [Device] {
        struct Devices: Decodable { let items: [Device] }
        let (bridge, config) = (bridge, try paired().config)
        return try await Self.network { try bridge.call("devices", ["config": config], as: Devices.self).items }
    }

    /// Revoke a device on the relay. Revoking this one also forgets the
    /// account locally, so its stored credentials go too. Sync pauses while
    /// this device's revocation runs and resumes if it fails.
    func revoke(_ device: String) async throws {
        let saved = try paired()
        let current = device.lowercased() == saved.deviceID.lowercased()
        let enabled = syncEnabled
        if current {
            try beginPairingChange()
            setEnabled(false)
        }
        let bridge = bridge
        do {
            try await Self.network { try bridge.call("revoke", ["config": saved.config, "deviceId": device]) }
        } catch {
            setEnabled(enabled)
            throw error
        }
        if current { try pairing.forget() }
    }

    /// Forget the pairing on this device only. Its credential stays valid on
    /// the relay until another device revokes it. Local history stays.
    func forget() throws {
        let enabled = syncEnabled
        try beginPairingChange()
        setEnabled(false)
        do { try bridge.call("forgetAccount") }
        catch {
            setEnabled(enabled)
            throw error
        }
        try pairing.forget()
    }

    func sync() async throws -> SyncReply {
        try Task.checkCancellation()
        guard syncEnabled else { throw Problem("Sync is turned off.") }
        let (bridge, config) = (bridge, try paired().config)
        return try await Task.detached(priority: .utility) {
            try bridge.call("sync", ["config": config], as: SyncReply.self)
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
