import AppKit

final class MacIO {
    private let agent: (Data) -> Data
    private let capture: ([String: Any]) -> Void
    private let report: (String) -> Void
    private var server: AgentSocket?
    private var timer: DispatchSourceTimer?
    private let boardQueue = DispatchQueue(label: "Draupnir.pasteboard", qos: .userInitiated)
    private let transfers = DispatchQueue(label: "Draupnir.remote", qos: .utility)
    private let processing = DispatchQueue(label: "Draupnir.capture", qos: .utility)
    private let available = DispatchSemaphore(value: 3)
    static let concealedSeconds: TimeInterval = 60

    // Access only on boardQueue. All writes, including agent pastes, share this queue.
    private var paused = true
    private var ignoreRemote = false
    private var deniedBundles = Set<String>()
    private var suspendFullscreen = false
    private var lastChange: Int?
    private var accessDenied = false
    private var transferPending = false

    init(agent: @escaping (Data) -> Data, capture: @escaping ([String: Any]) -> Void,
         report: @escaping (String) -> Void) {
        self.agent = agent
        self.capture = capture
        self.report = { message in DispatchQueue.main.async { report(message) } }
    }

    func configure(paused: Bool, ignoreRemote: Bool, deniedBundles: Set<String>, suspendFullscreen: Bool) {
        boardQueue.async {
            self.paused = paused
            self.ignoreRemote = ignoreRemote
            self.deniedBundles = deniedBundles
            self.suspendFullscreen = suspendFullscreen
        }
    }

    /// Answer agents on the socket in the locked data directory.
    func listen(_ lock: InstanceLock) throws {
        server = try AgentSocket(lock: lock, handle: { [weak self] data, deadline, connected in
            guard let self else { throw AgentSocket.Failure.connection }
            return try self.handle(data, deadline: deadline, connected: connected)
        }, report: report)
    }

    func startCapture() {
        let timer = DispatchSource.makeTimerSource(queue: boardQueue)
        timer.schedule(deadline: .now(), repeating: .milliseconds(240), leeway: .milliseconds(30))
        timer.setEventHandler { [weak self] in autoreleasepool { self?.observe(.general) } }
        self.timer = timer
        timer.resume()
    }

    func stop() {
        timer?.cancel()
        timer = nil
        server = nil
        boardQueue.sync { paused = true }
    }

    func target() -> String? { PasteTarget.current()?.name }

    /// Take a snapshot of the clipboard before a human paste, while the drawer
    /// is still up, so an unrestorable clipboard can be explained inline.
    func preflight(completion: @escaping (ClipboardSnapshot) -> Void) {
        boardQueue.async {
            let snapshot = ClipboardSnapshot.take(.general)
            DispatchQueue.main.async { completion(snapshot) }
        }
    }

    /// An explicit copy from the drawer. Concealed content is cleared after
    /// 60 seconds if it is still on the clipboard.
    func copy(item: [String: Any], concealed: Bool, completion: @escaping (Result<Void, Error>) -> Void) {
        boardQueue.async {
            let result = Result {
                let count = try Paste.copy(PasteContent(item), concealed: concealed, to: .general)
                self.lastChange = count
                guard concealed else { return }
                self.boardQueue.asyncAfter(deadline: .now() + MacIO.concealedSeconds) {
                    if let cleared = Paste.clear(.general, ifStill: count) { self.lastChange = cleared }
                }
            }
            DispatchQueue.main.async { completion(result) }
        }
    }

    /// A paste chosen in the drawer. Call on the main thread, after the drawer
    /// hid. `allowUnrestorable` is the user's confirmation after the preflight.
    func paste(item: [String: Any], target: String, concealed: Bool, prepared: ClipboardSnapshot?,
               allowUnrestorable: Bool, completion: @escaping (Result<Paste.Outcome, Error>) -> Void) {
        let key = PasteKey.current()
        let deadline = DispatchTime.now() + 5
        boardQueue.async {
            let result = Result {
                try self.inject(PasteContent(item), target: target, concealed: concealed, prepared: prepared,
                                allowUnrestorable: allowUnrestorable, key: key, deadline: deadline)
            }
            DispatchQueue.main.async { completion(result) }
        }
    }

    /// Call on the pasteboard queue.
    private func inject(_ content: PasteContent, target: String, concealed: Bool, prepared: ClipboardSnapshot?,
                        allowUnrestorable: Bool, key: CGKeyCode, deadline: DispatchTime,
                        connected: () -> Bool = { true }) throws -> Paste.Outcome {
        guard AXIsProcessTrusted() else {
            throw Paste.Abort(.permissionRequired, "Allow Accessibility access for Draupnir to paste.")
        }
        guard let before = PasteTarget.current(), before.name == target else {
            throw Paste.Abort(.targetMismatch, "The target window is no longer in front. Nothing was pasted.")
        }
        guard let down = CGEvent(keyboardEventSource: nil, virtualKey: key, keyDown: true),
              let up = CGEvent(keyboardEventSource: nil, virtualKey: key, keyDown: false)
        else { throw Paste.Abort(.error, "Could not prepare the paste keystroke.") }
        down.flags = .maskCommand
        up.flags = .maskCommand
        return try Paste.transaction(.general, content: content, concealed: concealed, prepared: prepared,
                                     allowUnrestorable: allowUnrestorable, deadline: deadline,
                                     connected: connected, verify: {
            guard let current = PasteTarget.current() else { return false }
            return current.name == target && current.pid == before.pid
        }, send: {
            down.postToPid(before.pid)
            up.postToPid(before.pid)
        }, restored: { self.lastChange = $0 })
    }

    private func handle(_ data: Data, deadline: DispatchTime, connected: () -> Bool) throws -> Data {
        guard let request = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw AgentSocket.Failure.connection
        }
        if request["op"] as? String == "target" {
            if let target = target() { return try JSONSerialization.data(withJSONObject: ["ok": true, "target": target]) }
            return Data(#"{"ok":false,"error":"No unambiguous foreground window.","code":"not_found"}"#.utf8)
        }
        let response = agent(data)
        guard let reply = try JSONSerialization.jsonObject(with: response) as? [String: Any]
        else { throw AgentSocket.Failure.connection }
        guard reply["inject"] != nil else { return response }
        let result: [String: Any]
        do {
            guard reply["ok"] as? Bool == true, reply["inject"] as? Bool == true,
                  let target = reply["target"] as? String, let text = reply["text"] as? String
            else { throw Paste.Abort(.invalid, "Invalid paste request.") }
            // The agent's own deadline, when it is sooner than the connection's.
            let requested = (request["deadline"] as? NSNumber).map {
                DispatchTime.now() + .milliseconds(Int($0.int64Value - Int64(Date().timeIntervalSince1970 * 1000)))
            }
            // Text Input Sources answer only on the main thread, which never waits on this queue.
            let key = DispatchQueue.main.sync { PasteKey.current() }
            let outcome = try boardQueue.sync {
                try inject(PasteContent(["kind": "text", "text": text]), target: target,
                           concealed: reply["concealed"] as? Bool == true, prepared: nil, allowUnrestorable: false,
                           key: key, deadline: min(deadline, requested ?? deadline), connected: connected)
            }
            result = ["ok": true, "status": outcome.status.rawValue,
                      "delivery": outcome.delivered == true ? "delivered" : "not_requested"]
        } catch let abort as Paste.Abort {
            if abort.code == .disconnected { throw AgentSocket.Failure.connection }
            result = ["ok": false, "status": "aborted", "code": abort.code.rawValue, "error": abort.message]
        }
        return try JSONSerialization.data(withJSONObject: result)
    }

    private func observe(_ board: NSPasteboard) {
        let count = board.changeCount
        let previous = lastChange
        lastChange = count
        guard previous != nil, count != previous, !paused else { return }
        if #available(macOS 15.4, *), board.accessBehavior == .alwaysDeny {
            if !accessDenied { report("Draupnir cannot read the clipboard. Review Paste from Other Apps in System Settings.") }
            accessDenied = true
            return
        }
        accessDenied = false
        let app = NSWorkspace.shared.frontmostApplication
        let bundle = app?.bundleIdentifier ?? ""
        guard deniedBundles.isEmpty || (!bundle.isEmpty && !deniedBundles.contains(bundle)),
              !suspendFullscreen || PasteTarget.current()?.fullscreen != true,
              let types = board.types, Clipboard.excluded.isDisjoint(with: types) else { return }
        let remote = types.contains(.remote)
        guard !remote || !ignoreRemote else { return }
        let name = remote ? "Universal Clipboard" : (app?.localizedName ?? "Clipboard")
        if remote {
            boardQueue.asyncAfter(deadline: .now() + .milliseconds(450)) {
                self.readRemote(board, count: count, source: name, bundle: bundle)
            }
        } else {
            let result = Result { try Clipboard.read(board) }
            if board.changeCount == count { enqueue(result, source: name, remote: false) }
        }
    }

    private func readRemote(_ board: NSPasteboard, count: Int, source: String, bundle: String) {
        guard !paused, !ignoreRemote, !deniedBundles.contains(bundle), board.changeCount == count else { return }
        guard !transferPending else {
            report("A Universal Clipboard transfer is still pending. Item skipped.")
            return
        }
        // NSPasteboard has no cancellation primitive. Limit it to one outstanding
        // fetch, discard late results and leave paste and local capture responsive.
        transferPending = true
        let deadline = DispatchTime.now() + 3
        let timeout = DispatchWorkItem { [weak self] in self?.report("Universal Clipboard transfer timed out.") }
        boardQueue.asyncAfter(deadline: deadline, execute: timeout)
        transfers.async {
            let result = Result { try Clipboard.read(board) }
            self.boardQueue.async {
                self.transferPending = false
                guard DispatchTime.now() < deadline else { return }
                timeout.cancel()
                guard !self.paused, !self.ignoreRemote, !self.deniedBundles.contains(bundle),
                      board.changeCount == count else { return }
                self.enqueue(result, source: source, remote: true)
            }
        }
    }

    private func enqueue(_ result: Result<Clipboard.Clip?, Error>, source: String, remote: Bool) {
        guard case .success(let clip) = result else {
            report("Clipboard item could not be read.")
            return
        }
        guard let clip else { return }
        guard available.wait(timeout: .now()) == .success else {
            report("Clipboard capture is busy. An item was skipped.")
            return
        }
        processing.async {
            defer { self.available.signal() }
            autoreleasepool {
                do { self.capture(try clip.request(source: source, remote: remote)) }
                catch let error as Images.Failure { self.report(error.localizedDescription) }
                catch { self.report("Could not process clipboard item.") }
            }
        }
    }
}
