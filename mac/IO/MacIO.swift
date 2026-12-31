import AppKit
import Carbon

/// The Mac side of Draupnir's clipboard: capture, paste, copy and the agent
/// socket. The board queue serializes paste transactions and capture decisions.
final class MacIO {
    /// The general pasteboard, except in the footprint probe.
    private let board: NSPasteboard
    private let agent: (Data) -> Data
    private let audit: ([String: Any]) throws -> Void
    private let agentProblem: (String) -> Void
    private var server: AgentSocket?
    private var timer: DispatchSourceTimer?
    private let boardQueue = DispatchQueue(label: "Draupnir.pasteboard", qos: .userInitiated)
    private lazy var watcher = ClipboardWatcher(board: board, queue: boardQueue, origin: {
        let app = NSWorkspace.shared.frontmostApplication
        return .init(bundle: app?.bundleIdentifier, name: app?.localizedName)
    }, fullscreen: PasteTarget.frontIsFullscreen, ocr: OCR.text(in:), deliver: capture)
    private let capture: (ClipboardWatcher.Event) -> Void
    /// How long a concealed copy stays on the clipboard.
    private let concealedLifetime: TimeInterval
    /// Draupnir's concealed copy still waiting to be cleared. Only on `boardQueue`.
    private var concealedCopy: ConcealedCopy?
    private let sessionLock = NSLock()
    private var session = 0
    private var stopped = false
    private weak var activeDelivery: PasteDelivery?

    func track(_ delivery: PasteDelivery) {
        sessionLock.withLock { activeDelivery = delivery }
    }

    private func endSession(stopping: Bool = false) {
        let active = sessionLock.withLock {
            if stopping { stopped = true }
            session += 1
            return activeDelivery
        }
        active?.withdraw()
    }

    /// A queued write or an in-progress preflight must not publish after a lock.
    private func sessionCheck() -> () -> Bool {
        let start = sessionLock.withLock { session }
        return { self.sessionLock.withLock { !self.stopped && self.session == start } }
    }

    /// `capture` receives capture requests on a background queue, in copy
    /// order, and skips and access changes on the pasteboard queue.
    init(board: NSPasteboard, agent: @escaping (Data) -> Data, capture: @escaping (ClipboardWatcher.Event) -> Void,
         agentProblem: @escaping (String) -> Void, audit: @escaping ([String: Any]) throws -> Void,
         concealedLifetime: TimeInterval = 60) {
        self.audit = audit
        self.board = board
        self.agent = agent
        self.capture = capture
        self.agentProblem = agentProblem
        self.concealedLifetime = concealedLifetime
    }

    func configure(_ options: ClipboardWatcher.Options) {
        boardQueue.async {
            // Account for changes during sleep before allowing capture again.
            if self.watcher.options.sessionPaused && !options.sessionPaused { self.watcher.poll() }
            self.watcher.options = options
        }
    }

    /// Answer agents on the socket in the locked data directory.
    func listen(_ lock: InstanceLock, accepted: @escaping () -> Void = {}) throws {
        server = try AgentSocket(lock: lock, accepted: accepted, handler: { [weak self] in
            let valid = self?.sessionCheck()
            return { [weak self] data, deadline, connected in
                guard let self, let valid else { throw AgentSocket.Failure.connection }
                return try self.handle(data, deadline: deadline, valid: valid, connected: connected)
            }
        }, report: agentProblem)
    }

    func startCapture() {
        let timer = DispatchSource.makeTimerSource(queue: boardQueue)
        timer.schedule(deadline: .now(), repeating: .milliseconds(240), leeway: .milliseconds(30))
        timer.setEventHandler { [weak self] in
            autoreleasepool {
                guard let self else { return }
                let count = self.board.changeCount
                self.watcher.poll(count)
                if let copy = self.concealedCopy, copy.generation == count, copy.expires <= Date() {
                    self.clearConcealedCopy()
                }
            }
        }
        self.timer = timer
        timer.resume()
    }

    /// At quit: stop capture and agents, clear a concealed copy still on the
    /// clipboard and hand over the captures still being prepared (images
    /// without OCR, as private). Waits a bounded time; what is left then is
    /// logged, because the app is going away.
    func stop() {
        endSession(stopping: true)
        timer?.cancel()
        timer = nil
        server = nil
        var drained = false
        let finished = onBoard(within: .seconds(8)) {
            self.watcher.options.paused = true
            self.clearConcealedCopy()
            drained = self.watcher.drain(within: .seconds(5))
        }
        if !finished || !drained {
            NSLog("Draupnir quit before a paste or capture in progress finished; a concealed copy or a capture may remain.")
        }
    }

    /// Suspend capture and withdraw Draupnir's concealed copy when the screen
    /// locks or the Mac sleeps. Returns false when a paste in
    /// progress delayed it; it then happens as soon as that paste ends.
    @discardableResult
    func clearConcealed() -> Bool {
        endSession()
        return onBoard(within: .seconds(3)) {
            self.watcher.options.sessionPaused = true
            self.clearConcealedCopy()
        }
    }

    func resume(newSession: Bool) {
        if newSession { endSession() }
        boardQueue.async {
            if let copy = self.concealedCopy, copy.expires <= Date() { self.clearConcealedCopy() }
        }
    }

    /// Run `work` on the pasteboard queue and wait for it at most `limit`.
    /// The main thread never waits there without a limit: a paste or snapshot
    /// in progress may itself be waiting for the main thread, where AppKit
    /// serves Draupnir's own clipboard content. `work` runs either way;
    /// returns whether it finished in time.
    private func onBoard(within limit: DispatchTimeInterval, _ work: @escaping () -> Void) -> Bool {
        let done = DispatchSemaphore(value: 0)
        boardQueue.async {
            work()
            done.signal()
        }
        return done.wait(timeout: .now() + limit) == .success
    }

    private var cleanupFailed = false {
        didSet { if cleanupFailed != oldValue { capture(.cleanupFailed(cleanupFailed)) } }
    }

    /// Call on the pasteboard queue.
    private func clearConcealedCopy() {
        do {
            if let cleared = try Paste.withdraw(&concealedCopy, from: board) { watcher.own(cleared) }
            if concealedCopy == nil { cleanupFailed = false }
        } catch {
            cleanupFailed = true
        }
    }

    /// Nil when no single window is in front. Throws when macOS does not allow
    /// Draupnir to paste into the front app.
    func target() throws -> String? { try PasteTarget.current()?.name }

    /// How far ahead an agent request deadline may lie, as the core allows.
    private static let maxDeadlineAhead: Int64 = 60_000

    private static let agentNameBytes = Set("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-".utf8)

    private static func nowMillis() -> Int64 { Int64(Date().timeIntervalSince1970 * 1000) }

    /// Answer `target`, the one agent operation the shell handles itself. It
    /// checks the delivery fields the core checks for every other operation
    /// (agent name syntax, a UUID `requestId`, a whole-millisecond `deadline`
    /// at most 60 s ahead) before asking the system, and the deadline again
    /// afterwards, so a late answer never names a past moment's window. Being
    /// read-only, it is not audited or replayed, and the core's
    /// credential-looking-name check does not apply.
    static func answerTarget(_ request: [String: Any], now: () -> Int64 = nowMillis,
                             query: () throws -> String?) -> [String: Any] {
        func refusal(_ code: String, _ error: String) -> [String: Any] { ["ok": false, "code": code, "error": error] }
        let agent = request["agent"] as? String ?? ""
        guard (1...64).contains(agent.utf8.count), agent.utf8.allSatisfy(agentNameBytes.contains)
        else { return refusal("invalid", "agent must be 1–64 letters, digits, '.', '_' or '-'") }
        guard let id = request["requestId"] as? String, UUID(uuidString: id) != nil
        else { return refusal("invalid", "requestId must be a UUID") }
        // JSON true and 1.5 are numbers to Foundation, but not deadlines.
        guard let number = request["deadline"] as? NSNumber,
              CFGetTypeID(number) != CFBooleanGetTypeID(), !CFNumberIsFloatType(number),
              let deadline = Int64(exactly: number)
        else { return refusal("invalid", "deadline must be whole Unix milliseconds") }
        guard deadline <= now() + maxDeadlineAhead else { return refusal("invalid", "deadline too far ahead") }
        let expired = refusal("expired", "the request deadline passed before Draupnir could run it")
        guard now() <= deadline else { return expired }
        let window = Result { try query() }
        guard now() <= deadline else { return expired }
        switch window {
        case .success(let window?): return ["ok": true, "target": window]
        case .success(nil): return refusal("not_found", "No unambiguous foreground window.")
        case .failure(let error):
            return refusal(((error as? Paste.Abort)?.code ?? .error).rawValue, error.localizedDescription)
        }
    }

    /// Whether secure event input is on system-wide (a password field, or
    /// Secure Keyboard Entry in a terminal). Nothing is captured meanwhile.
    /// Readable from any thread.
    var secureInput: Bool { IsSecureEventInputEnabled() }

    /// Take a snapshot of the clipboard before a human paste, while the drawer
    /// is still up, so an unrestorable clipboard can be explained inline.
    func preflight(completion: @escaping (ClipboardSnapshot) -> Void) {
        boardQueue.async {
            let snapshot = ClipboardSnapshot.take(self.board, own: self.concealedCopy)
            DispatchQueue.main.async { completion(snapshot) }
        }
    }

    /// An explicit copy from the drawer. Concealed content is cleared after
    /// `concealedLifetime` if it is still on the clipboard, also when a paste
    /// put it back meanwhile. The deadline is wall-clock time, so time asleep counts.
    func copy(item: [String: Any], concealed: Bool, expires: Date = .distantFuture,
              completion: @escaping (Result<Void, Error>) -> Void) {
        let valid = sessionCheck()
        boardQueue.async {
            let result = Result {
                let content = try PasteContent(item)
                let until = min(expires, Date() + self.concealedLifetime)
                guard valid(), until > Date() else { throw Paste.Abort(.expired, "The copy expired.") }
                let copied = try Paste.copy(content, concealed: concealed, to: self.board)
                self.watcher.own(copied.generation)
                self.cleanupFailed = false
                guard concealed else { return }
                self.concealedCopy = ConcealedCopy(transaction: copied.transaction, generation: copied.generation,
                                                   expires: until)
                self.boardQueue.asyncAfter(wallDeadline: .now() + max(0, until.timeIntervalSinceNow)) {
                    guard self.concealedCopy?.transaction == copied.transaction else { return }
                    self.clearConcealedCopy()
                }
            }
            DispatchQueue.main.async { completion(result) }
        }
    }

    /// A paste chosen in the drawer. Call on the main thread, after the drawer
    /// hid. `allowUnrestorable` is the user's confirmation after the preflight.
    func paste(item: [String: Any], target: String, concealed: Bool, prepared: ClipboardSnapshot?,
               allowUnrestorable: Bool, completion: @escaping (Result<Paste.Outcome, Error>) -> Void) {
        let key = KeyLayout.pasteKey()
        let deadline = DispatchTime.now() + 5
        let valid = sessionCheck()
        boardQueue.async {
            let result = Result {
                try self.inject(PasteContent(item), target: target, protection: concealed ? .secret : .ordinary,
                                prepared: prepared,
                                allowUnrestorable: allowUnrestorable, key: key, deadline: deadline, valid: valid)
            }
            DispatchQueue.main.async { completion(result) }
        }
    }

    /// Call on the pasteboard queue.
    private func inject(_ content: PasteContent, target: String, protection: Paste.Protection, prepared: ClipboardSnapshot?,
                        allowUnrestorable: Bool, key: CGKeyCode, deadline: DispatchTime,
                        valid: () -> Bool, connected: () -> Bool = { true }) throws -> Paste.Outcome {
        guard let before = try PasteTarget.current(), before.name == target else {
            throw Paste.Abort(.targetMismatch, "The target window is no longer in front. Nothing was pasted.")
        }
        guard let down = CGEvent(keyboardEventSource: nil, virtualKey: key, keyDown: true),
              let up = CGEvent(keyboardEventSource: nil, virtualKey: key, keyDown: false)
        else { throw Paste.Abort(.error, "Could not prepare the paste keystroke.") }
        down.flags = .maskCommand
        up.flags = .maskCommand
        return try watcher.pasting { observe in
            try Paste.transaction(board, content: content, protection: protection, prepared: prepared, own: concealedCopy,
                                  allowUnrestorable: allowUnrestorable, deadline: deadline,
                                  track: track, connected: connected, verify: { () throws(Paste.Abort) in
                guard let current = try PasteTarget.current() else { return false }
                return current.name == target && current.pid == before.pid && valid()
            }, send: {
                down.postToPid(before.pid)
                up.postToPid(before.pid)
            }, changed: { change in
                observe(change)
                // The restored concealed copy keeps its original expiry.
                if case .restored(let count, let previous) = change, self.concealedCopy?.generation == previous {
                    self.concealedCopy?.generation = count
                }
            })
        }
    }

    private func handle(_ data: Data, deadline: DispatchTime, valid: () -> Bool, connected: () -> Bool) throws -> Data {
        guard let request = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw AgentSocket.Failure.connection
        }
        let ended = Paste.Abort(.refused, "The session ended before the request could run.")
        guard valid() else { return try JSONSerialization.data(withJSONObject: ended.refusal) }
        if request["op"] as? String == "target" {
            let answer = Self.answerTarget(request, query: target)
            return try JSONSerialization.data(withJSONObject: valid() ? answer : ended.refusal)
        }
        let response = agent(data)
        guard let reply = try JSONSerialization.jsonObject(with: response) as? [String: Any]
        else { throw AgentSocket.Failure.connection }
        guard reply["inject"] != nil else { return response }
        guard let id = reply["auditId"] as? String, UUID(uuidString: id) != nil else {
            agentProblem("Agent paste stopped because its approval had no audit identifier.")
            return try JSONSerialization.data(withJSONObject: Paste.Abort(.invalid, "Invalid paste approval.").refusal)
        }
        let result = try attempt(auditID: id) {
            guard valid() else { throw ended }
            guard reply["ok"] as? Bool == true, reply["inject"] as? Bool == true,
                  let target = reply["target"] as? String, let text = reply["text"] as? String
            else { throw Paste.Abort(.invalid, "Invalid paste request.") }
            // The agent's own deadline, when it is sooner than the connection's.
            let requested = (request["deadline"] as? NSNumber).map {
                DispatchTime.now() + .milliseconds(Int($0.int64Value - Self.nowMillis()))
            }
            // Text Input Sources answer only on the main thread, which never waits on this queue.
            let key = DispatchQueue.main.sync { KeyLayout.pasteKey() }
            return try boardQueue.sync {
                guard valid() else { throw ended }
                return try inject(PasteContent(["kind": "text", "text": text]), target: target,
                           protection: reply["concealed"] as? Bool == true ? .secret : .concealed, prepared: nil,
                           allowUnrestorable: false,
                           key: key, deadline: min(deadline, requested ?? deadline), valid: valid, connected: connected)
            }
        }
        return try JSONSerialization.data(withJSONObject: result)
    }

    /// The private approval ID never crosses the socket. Reporting is separate
    /// from execution, even if the client disconnected or the report fails.
    func attempt(auditID: String, paste: () throws -> Paste.Outcome) throws -> [String: Any] {
        func report(_ outcome: String, code: String? = nil) {
            var fields: [String: Any] = ["op": "auditOutcome", "auditId": auditID, "outcome": outcome]
            fields["code"] = code
            do { try audit(fields) }
            catch { agentProblem("Could not record an agent paste outcome. Check Activity before trying again.") }
        }
        do {
            let outcome = try paste()
            let delivery = outcome.delivered == true ? "delivered" : "not_requested"
            report(delivery)
            if outcome.status == .restoreFailed { agentProblem("An agent paste could not restore the previous clipboard.") }
            return ["ok": true, "status": outcome.status.rawValue, "delivery": delivery]
        } catch {
            let abort = error as? Paste.Abort ?? Paste.Abort(.error, "The agent paste failed.")
            report("refused", code: abort.code.rawValue)
            if abort.previousLost { agentProblem("An agent paste stopped and could not restore the previous clipboard.") }
            if abort.code == .disconnected { throw AgentSocket.Failure.connection }
            return abort.refusal
        }
    }
}
