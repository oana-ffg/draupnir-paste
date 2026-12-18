import CoreGraphics
import CryptoKit
import Foundation

final class ManualClock: WallClock, @unchecked Sendable {
    private let lock = NSLock()
    private var time = Date(timeIntervalSince1970: 1_800_000_000)
    var now: Date { lock.withLock { time } }
    func advance(_ seconds: TimeInterval) { lock.withLock { time.addTimeInterval(seconds) } }
}

/// Block a synchronous bridge operation only after recording it. The
/// async test can await entry, change state and explicitly let it return.
final class Turnstile: @unchecked Sendable {
    private let gate = DispatchSemaphore(value: 0)
    private let signal = AsyncStream<Void>.makeStream()
    func enter() {
        signal.continuation.yield()
        gate.wait()
    }
    func entered() async {
        var iterator = signal.stream.makeAsyncIterator()
        _ = await iterator.next()
    }
    func release() { gate.signal() }
}

final class ScriptedBridge: @unchecked Sendable {
    private let lock = NSLock()
    private var replies: [String: [Result<Data, CoreError>]] = [:]
    private var history: [String] = []
    private var texts: [String] = []
    var capturedTexts: [String] { lock.withLock { texts } }
    private var holds: [String: Turnstile] = [:]
    var operations: [String] { lock.withLock { history } }

    func hold(_ op: String) -> Turnstile {
        let turn = Turnstile()
        lock.withLock { holds[op] = turn }
        return turn
    }

    func reply(_ op: String, _ fields: [String: Any]) throws {
        let data = try JSONSerialization.data(withJSONObject: fields.merging(["ok": true]) { $1 })
        lock.withLock { replies[op, default: []].append(.success(data)) }
    }

    func fail(_ op: String, _ code: CoreError.Code, _ message: String = "Scripted failure") {
        lock.withLock { replies[op, default: []].append(.failure(CoreError(code: code, message: message))) }
    }

    var bridge: Bridge {
        Bridge(send: { [self] data, _ in
            let request = try JSONSerialization.jsonObject(with: data) as! [String: Any]
            let op = request["op"] as! String
            let (hold, reply) = lock.withLock {
                history.append(op)
                if op == "capture", let text = request["text"] as? String { texts.append(text) }
                let next = replies[op]?.isEmpty == false ? replies[op]?.removeFirst() : nil
                return (holds.removeValue(forKey: op), next)
            }
            hold?.enter()
            if let reply { return try reply.get() }
            let fields: [String: Any]
            switch op {
            case "open", "edit", "declassify", "forgetAccount", "revoke": fields = [:]
            case "boards": fields = ["labels": ["private"]]
            case "list", "devices": fields = ["items": []]
            case "sync", "maintain": fields = ["problems": [], "more": false, "quarantined": 0]
            default: fatalError("Unexpected bridge call \(op)")
            }
            return try JSONSerialization.data(withJSONObject: fields.merging(["ok": true]) { $1 })
        }, attachment: { _ in fatalError("Unexpected attachment request") })
    }
}

@MainActor
final class SimulatedPhone: System, Pasteboard, Authenticator {
    var protectedDataAvailable = true
    var publications: [(text: String?, expires: Date?)] = []
    var prompts = 0
    var invalidations = 0
    var suspendPrompt = false
    var answer: CheckedContinuation<Bool, Never>?
    var refreshes = 0
    func publish(_ representations: [String: Any], expires: Date?) {
        publications.append((representations["public.utf8-plain-text"] as? String, expires))
    }
    func scheduleRefresh() async throws { refreshes += 1 }
    func authenticate(reason: String) async throws(AuthenticationFailure) {
        prompts += 1
        if suspendPrompt {
            let yes = await withCheckedContinuation { answer = $0 }
            answer = nil
            if !yes { throw .cancelled }
        }
    }
    func invalidate() { invalidations += 1 }
}

@MainActor
final class ModelRig {
    let calls = ScriptedBridge()
    let pairing = MemoryPairing()
    let preferences = MemoryPreferences()
    let clock = ManualClock()
    let phone = SimulatedPhone()
    let outbox: Outbox
    let journal: SyncJournal
    let history: History
    init(_ root: URL) throws {
        let directory = try Tests.folder(root.appending(path: UUID().uuidString))
        outbox = Outbox(directory: directory, key: SymmetricKey(size: .bits256))
        try outbox.ensureGeneration()
        journal = SyncJournal { directory.appending(path: "sync-state.json") }
        history = History(directory: directory, key: Data(count: 32))
    }
    func model(storage: HistoryStore? = nil, recognition: Recognition? = nil, sharing: OutboxStore? = nil) -> HistoryModel {
        let (outbox, history, phone) = (outbox, history, phone)
        return HistoryModel(services: Services(
            bridge: calls.bridge, preferences: preferences, pairing: pairing, journal: journal, clock: clock,
            outbox: sharing ?? outbox.store, history: storage ?? HistoryStore(directory: { history.directory },
                read: { history.key }, create: { fatalError("Unexpected key creation") }), recognize: { try recognition?.recognize($0) ?? "" },
            authenticator: { phone }, pasteboard: phone, system: phone))
    }

    static func row(id: String = "clip", text: String = "masked", hidden: Bool = true, created: Int64 = 123) -> [String: Any] {
        ["id": id, "kind": "text", "text": text, "private": hidden, "thumb": false,
         "device": "Device", "source": "Test", "label": "", "agent": "", "purpose": "",
         "created": created, "pinned": false, "remote": false]
    }
    static func clip(id: String = "clip", hidden: Bool = true, created: Int64 = 123) throws -> Clip {
        try JSONDecoder().decode(Clip.self, from: JSONSerialization.data(
            withJSONObject: row(id: id, hidden: hidden, created: created)))
    }
}
