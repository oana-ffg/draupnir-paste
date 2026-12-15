import AppKit
import Carbon

/// Turns each new copy on a pasteboard into a capture request. All pasteboard
/// access happens on the pasteboard queue; requests are prepared one at a
/// time, oldest first, so history keeps the order of the copies.
final class ClipboardWatcher {
    struct Options {
        var paused = true
        var ignoreRemote = false
        /// Bundle IDs whose copies are never kept.
        var denied: Set<String> = []
        /// Skip copies while the frontmost window is known to be full screen.
        var suspendFullscreen = false
    }

    /// The app in front when a copy was observed.
    struct Origin {
        let bundle: String?
        let name: String?
    }

    /// Why a copy was not saved. Excluded apps and marked copies are by design and not reported.
    enum Skip: Hashable {
        case tooLarge, unreadable, unsupported
        /// Images arrived faster than they could be saved and the queue was full.
        case backlog
        /// No app could be named for the copy, so whether it came from an excluded app is unknown.
        case unknownOrigin
        /// A remote transfer or local provider did not finish within its time limit.
        case remoteTimeout, localTimeout
    }

    enum Event {
        /// A capture request, delivered on the processing queue in copy order.
        case captured([String: Any])
        case skipped(Skip)
        /// Whether Draupnir may read the clipboard changed.
        case access(ClipboardAccess)
    }

    /// The most data waiting to be saved, text included. Images and rich
    /// text over it are skipped or kept as plain text; text is never dropped.
    static let budget = 256 * 1024 * 1024

    private let board: NSPasteboard
    private let queue: DispatchQueue
    private let local = PasteboardReader("Draupnir.local")
    private let processing = DispatchQueue(label: "Draupnir.capture", qos: .utility)
    /// Universal Clipboard reads wait for the network here, never on `queue`.
    private let transferRead: (@escaping () -> Void) -> Void
    private let schedule: (DispatchTimeInterval, @escaping () -> Void) -> Void
    private let origin: () -> Origin
    private let fullscreen: () -> Bool
    private let secureInput: () -> Bool
    private let access: (NSPasteboard) -> ClipboardAccess
    private let ocr: (Data) throws -> String
    private let deliver: (Event) -> Void
    private let budget: Int
    private let remoteDelay: DispatchTimeInterval
    private let remoteTimeout: DispatchTimeInterval

    // Only on `queue`.
    var options = Options() {
        didSet { if options.paused || options.ignoreRemote { remote = nil } }
    }
    private var lastChange: Int?
    private var lastAccess: ClipboardAccess?
    private var queued = 0

    /// A paste may restore this same copy under a new generation. Its ID
    /// and timeout survive the restore. A new copy gets its own deadline,
    /// even while an earlier, uncancellable read is still stuck.
    private struct Remote {
        let id: Int
        let created: Int
        var count: Int
        var ready = false
    }
    private var remote: Remote?
    private var reading = false

    /// Set at quit: images still waiting are kept as private without OCR.
    private let finishLock = NSLock()
    private var finishing = false

    /// `secureInput`: whether secure event input is on (a password field, or
    /// Secure Keyboard Entry in a terminal); nothing is captured meanwhile.
    init(board: NSPasteboard, queue: DispatchQueue, origin: @escaping () -> Origin, fullscreen: @escaping () -> Bool,
         secureInput: @escaping () -> Bool = { IsSecureEventInputEnabled() },
         access: @escaping (NSPasteboard) -> ClipboardAccess = ClipboardAccess.of, ocr: @escaping (Data) throws -> String,
         budget: Int = budget, remoteDelay: DispatchTimeInterval = .milliseconds(450),
         remoteTimeout: DispatchTimeInterval = .seconds(3),
         schedule: ((DispatchTimeInterval, @escaping () -> Void) -> Void)? = nil,
         transferRead: @escaping (@escaping () -> Void) -> Void = { task in
             DispatchQueue.global(qos: .utility).async(execute: DispatchWorkItem(block: task))
         }, deliver: @escaping (Event) -> Void) {
        self.schedule = schedule ?? { delay, task in
            queue.asyncAfter(deadline: .now() + delay, execute: DispatchWorkItem(block: task))
        }
        self.transferRead = transferRead
        self.board = board
        self.queue = queue
        self.origin = origin
        self.fullscreen = fullscreen
        self.secureInput = secureInput
        self.access = access
        self.ocr = ocr
        self.budget = budget
        self.remoteDelay = remoteDelay
        self.remoteTimeout = remoteTimeout
        self.deliver = deliver
    }

    /// A change Draupnir made itself, which is not a copy.
    func own(_ count: Int) {
        dispatchPrecondition(condition: .onQueue(queue))
        lastChange = count
        remote = nil
    }

    /// Run a paste on `queue`. A copy not seen yet is captured before the
    /// paste replaces it, the generations Draupnir produces are not captured,
    /// and a Universal Clipboard copy waiting to be read follows the clipboard
    /// to the generation that restores it. Polling cannot see copies that came
    /// and went between two polls.
    func pasting<T>(_ paste: (_ changed: (Paste.Change) -> Void) throws -> T) rethrows -> T {
        dispatchPrecondition(condition: .onQueue(queue))
        poll()
        // Intermediate own writes may still be followed by a restore. Only
        // the final generation decides whether the pending transfer survives.
        defer { if remote?.count != lastChange { remote = nil } }
        return try paste { change in
            switch change {
            case .own(let count):
                lastChange = count
            case .restored(let count, let previous):
                lastChange = count
                if remote?.count == previous { remote?.count = count }
            }
        }
    }

    /// Look for a new copy. The first call only records where the clipboard stands.
    func poll() {
        dispatchPrecondition(condition: .onQueue(queue))
        let count = board.changeCount
        guard count != lastChange else { return }
        let first = lastChange == nil
        lastChange = count
        remote = nil
        guard !first, !options.paused else { return }
        let access = access(board)
        if access != lastAccess {
            lastAccess = access
            deliver(.access(access))
        }
        // Undecided: this read shows the system's one-time question.
        guard access == .allowed || access == .undecided, !paused() else { return }
        let created = Int(Date().timeIntervalSince1970)
        if board.types?.contains(.remote) == true {
            guard !options.ignoreRemote else { return }
            // Universal Clipboard data arrives over the network. Wait briefly; a
            // newer copy meanwhile replaces this one, and only the latest is kept.
            remote = Remote(id: count, created: created, count: count)
            schedule(remoteDelay) { [weak self] in
                guard let self, self.remote?.id == count else { return }
                self.remote?.ready = true
                self.schedule(self.remoteTimeout) { [weak self] in
                    guard let self, self.remote?.id == count else { return }
                    self.remote = nil
                    self.deliver(.skipped(.remoteTimeout))
                }
                self.startTransfer()
            }
            return
        }
        let app = origin()
        guard let result = local.run(within: 1, { [denied = options.denied] in
            self.read(count, observed: app.bundle, remote: false, denied: denied)
        }) else { return deliver(.skipped(.localTimeout)) }
        handle(result, count: count, source: app.name ?? "Clipboard", created: created, remote: false)
    }

    private func paused() -> Bool {
        secureInput() || (options.suspendFullscreen && fullscreen())
    }

    private func canRead() -> Bool {
        let state = access(board)
        return (state == .allowed || state == .undecided) && !options.paused && !paused()
    }

    private struct UnknownOrigin: Error {}

    /// Check the observed app before consulting providers, then inspect every
    /// item's type names before reading a single source marker. Read only the
    /// items just admitted. The transfer queue takes a snapshot of exclusions.
    private func read(_ count: Int, observed: String?, remote: Bool, denied: Set<String>) -> Result<Clipboard.Clip?, Error> {
        func excluded(_ name: String) -> Bool { name == Bundle.main.bundleIdentifier || denied.contains(name) }
        if let observed, excluded(observed) { return .success(nil) }
        guard board.changeCount == count, let items = board.pasteboardItems, !items.isEmpty,
              items.allSatisfy({ Clipboard.excluded.isDisjoint(with: $0.types) }) else { return .success(nil) }
        do {
            if try ClipboardSnapshot.isProtected(board.name) { return .success(nil) }
        } catch { return .failure(error) }
        var named = observed?.isEmpty == false
        for item in items where item.types.contains(.source) {
            guard board.changeCount == count else { return .success(nil) }
            if let name = item.string(forType: .source), !name.isEmpty {
                if excluded(name) { return .success(nil) }
                named = true
            }
        }
        guard named || remote || denied.isEmpty else { return .failure(UnknownOrigin()) }
        guard board.changeCount == count else { return .success(nil) }
        return Result { try Clipboard.read(items) }
    }

    private func handle(_ result: Result<Clipboard.Clip?, Error>, count: Int, source: String, created: Int, remote: Bool) {
        guard canRead(), board.changeCount == count else { return }
        switch result {
        case .failure(let error): deliver(.skipped(Self.skip(error)))
        case .success(let clip): if let clip { enqueue(clip, source: source, created: created, remote: remote) }
        }
    }

    private func startTransfer() {
        guard !reading, let target = remote, target.ready else { return }
        guard canRead(), !options.ignoreRemote, board.changeCount == target.count else {
            remote = nil
            return
        }
        reading = true
        let denied = options.denied
        transferRead { [weak self] in
            guard let self else { return }
            let result = self.read(target.count, observed: nil, remote: true, denied: denied)
            self.queue.async {
                self.reading = false
                // Start over for a replaced or restored copy, or new exclusions.
                guard self.remote?.id == target.id, self.remote?.count == target.count, self.options.denied == denied
                else { return self.startTransfer() }
                self.remote = nil
                self.handle(result, count: target.count, source: "Universal Clipboard", created: target.created, remote: true)
            }
        }
    }

    private func enqueue(_ clip: Clipboard.Clip, source: String, created: Int, remote: Bool) {
        var clip = clip
        if let data = clip.data, queued + data.count + clip.text.utf8.count > budget {
            guard let plain = clip.plain else { return deliver(.skipped(.backlog)) }
            clip = plain
        }
        let size = (clip.data?.count ?? 0) + clip.text.utf8.count
        queued += size
        processing.async { [self] in
            // At quit there is no time for OCR: the image is kept as private instead.
            let check: (Data) throws -> String = finishLock.withLock { finishing } ? { _ in throw OCR.Failed() } : ocr
            let event = autoreleasepool { () -> Event in
                do { return .captured(try clip.request(source: source, remote: remote, created: created, ocr: check)) }
                catch { return .skipped(Self.skip(error)) }
            }
            deliver(event)
            queue.async { self.queued -= size }
        }
    }

    /// At quit: images still waiting skip OCR and are kept as private. Waits
    /// at most `limit` for every capture to be handed over and returns
    /// whether they all were. Not on the processing queue.
    func drain(within limit: DispatchTimeInterval) -> Bool {
        finishLock.withLock { finishing = true }
        let done = DispatchSemaphore(value: 0)
        processing.async { done.signal() }
        return done.wait(timeout: .now() + limit) == .success
    }

    private static func skip(_ error: Error) -> Skip {
        switch error {
        case is UnknownOrigin: return .unknownOrigin
        case Images.Failure.tooLarge: return .tooLarge
        case is Clipboard.Unsupported: return .unsupported
        default: return .unreadable
        }
    }
}
