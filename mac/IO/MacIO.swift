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

    func start(directory: URL) throws {
        server = try AgentSocket(directory: directory, handle: { [weak self] data, deadline, connected in
            guard let self else { throw AgentSocket.Failure.connection }
            return try self.handle(data, deadline: deadline, connected: connected)
        }, report: report)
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

    func target() -> String? { Foreground.current()?.target }

    func copy(item: [String: Any], completion: @escaping (Result<Void, Error>) -> Void) {
        boardQueue.async {
            let result = Result { self.lastChange = try Paste.copy(item, to: .general) }
            DispatchQueue.main.async { completion(result) }
        }
    }

    func paste(item: [String: Any], target: String, sensitive: Bool, completion: @escaping (String) -> Void) {
        let deadline = DispatchTime.now() + 5
        boardQueue.async {
            let result: String
            do {
                let status = try self.inject(item, target: target, sensitive: sensitive, deadline: deadline)
                result = "Paste sent • clipboard \(status) • delivery unverified"
            } catch { result = error.localizedDescription }
            DispatchQueue.main.async { completion(result) }
        }
    }

    private func inject(_ item: [String: Any], target: String, sensitive: Bool, deadline: DispatchTime,
                        connected: () -> Bool = { true }) throws -> String {
        guard connected() else { throw AgentSocket.Failure.connection }
        let transient = try Paste.makeItem(item, sensitive: sensitive)
        return try Paste.swap(.general, item: transient, target: target, deadline: deadline, connected: connected) { self.lastChange = $0 }
    }

    private func handle(_ data: Data, deadline: DispatchTime, connected: () -> Bool) throws -> Data {
        guard let request = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw AgentSocket.Failure.connection
        }
        if request["op"] as? String == "target" {
            if let target = target() { return try JSONSerialization.data(withJSONObject: ["ok": true, "target": target]) }
            return Data(#"{"ok":false,"error":"No unambiguous foreground window."}"#.utf8)
        }
        let response = agent(data)
        guard let reply = try JSONSerialization.jsonObject(with: response) as? [String: Any]
        else { throw AgentSocket.Failure.connection }
        guard reply["inject"] != nil else { return response }
        let result: [String: Any]
        do {
            guard reply["ok"] as? Bool == true, reply["inject"] as? Bool == true,
                  let target = reply["target"] as? String, let text = reply["text"] as? String
            else { throw Paste.Aborted("Invalid paste request.") }
            let status = try boardQueue.sync {
                try inject(["text": text], target: target, sensitive: true, deadline: deadline, connected: connected)
            }
            result = ["ok": true, "status": status, "delivery": "delivery_unverified"]
        } catch {
            result = ["ok": false, "status": "aborted", "error": error.localizedDescription]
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
              !suspendFullscreen || Foreground.current()?.fullscreen == false,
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
                catch let error as Paste.Aborted { self.report(error.localizedDescription) }
                catch { self.report("Could not process clipboard item.") }
            }
        }
    }
}
