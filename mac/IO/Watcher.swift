import AppKit
import Carbon

/// Turns each new copy on a pasteboard into a capture request. All pasteboard
/// decisions run on the board queue. Separate readers fetch local and remote
/// data, then the processing queue prepares accepted copies in order.
final class ClipboardWatcher {
    struct Options {
        var paused = true
        var sessionPaused = false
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
    enum Skip: String {
        case tooLarge, unreadable, unsupported
        /// Images arrived faster than they could be saved and the queue was full.
        case backlog
        /// No app could be named for the copy, so whether it came from an excluded app is unknown.
        case unknownOrigin
        case localTimeout, remoteUnavailable
    }

    /// Follow the copy through the network read, image processing and history write.
    /// Pasteboard generations can be restored or reused, so they are not identities.
    struct Transfer: Equatable {
        let id = UUID()
        let started = DispatchTime.now()
    }

    enum Event {
        case pending(Transfer)
        case cancelled(Transfer)
        /// A privacy change stopped an announced transfer. Never logged.
        case interrupted(Transfer)
        case missedDuringLock
        case cleanupFailed(Bool)
        /// A capture request, delivered on the processing queue in copy order.
        case captured([String: Any], Transfer?)
        case skipped(Skip, Transfer? = nil)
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

    // Only on `queue`.
    var options = Options() {
        didSet {
            if options.sessionPaused { cancelTransfer(interrupted: true) }
            else if options.paused || options.ignoreRemote { cancelTransfer() }
        }
    }
    /// Universal Clipboard can expose an earlier generation again. Remember
    /// observations even while paused, without reading any types or contents.
    private var generations: [Int] = []
    private var lastChange: Int? { generations.last }

    @discardableResult
    private func observe(_ count: Int) -> Bool {
        guard count != lastChange else { return false }
        // A new local write may already have followed the rollback (9 → 19 → 10).
        // Below our observation window we cannot rule out a previously excluded copy.
        let restored = generations.contains(count) || generations.first.map { count < $0 } == true
        while let previous = generations.last, previous >= count { generations.removeLast() }
        generations.append(count)
        if generations.count > 64 { generations.removeFirst() }
        return restored
    }

    private var lastAccess: ClipboardAccess?
    private var queued = 0

    /// A paste may restore this same copy under a new generation.
    private struct Remote {
        let transfer = Transfer()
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
        self.deliver = deliver
    }

    /// A change Draupnir made itself, which is not a copy.
    func own(_ count: Int) {
        dispatchPrecondition(condition: .onQueue(queue))
        observe(count)
        cancelTransfer()
    }

    private func cancelTransfer(interrupted: Bool = false) {
        dispatchPrecondition(condition: .onQueue(queue))
        guard let target = remote else { return }
        remote = nil
        deliver(interrupted ? .interrupted(target.transfer) : .cancelled(target.transfer))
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
        defer { if remote?.count != lastChange { cancelTransfer() } }
        return try paste { change in
            switch change {
            case .own(let count):
                observe(count)
            case .restored(let count, let previous):
                observe(count)
                if remote?.count == previous { remote?.count = count }
            }
        }
    }

    /// Look for a new copy. The first call only records where the clipboard stands.
    func poll() { poll(board.changeCount) }

    func poll(_ count: Int) {
        dispatchPrecondition(condition: .onQueue(queue))
        guard count != lastChange else { return }
        let first = lastChange == nil
        if observe(count) {
            if let target = remote {
                remote = nil
                deliver(.skipped(.remoteUnavailable, target.transfer))
            }
            return
        }
        cancelTransfer()
        guard !first, !options.paused else { return }
        guard !options.sessionPaused else { return deliver(.missedDuringLock) }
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
            let target = Remote(created: created, count: count)
            remote = target
            deliver(.pending(target.transfer))
            schedule(remoteDelay) { [weak self] in
                guard let self, self.remote?.transfer == target.transfer else { return }
                self.remote?.ready = true
                self.startTransfer()
            }
            return
        }
        let app = origin()
        guard let result = local.run(within: 1, { [denied = options.denied] in
            self.read(count, observed: app.bundle, remote: false, denied: denied)
        }) else { return deliver(.skipped(.localTimeout)) }
        handle(result, count: count, source: app.name ?? "Clipboard", created: created, transfer: nil)
    }

    private func paused() -> Bool {
        secureInput() || (options.suspendFullscreen && fullscreen())
    }

    private func canRead() -> Bool {
        let state = access(board)
        return (state == .allowed || state == .undecided) && !options.paused && !options.sessionPaused && !paused()
    }

    private struct UnknownOrigin: Error {}

    /// Check the observed app before consulting providers, then inspect every
    /// item's type names before reading a single source marker. Read only the
    /// items just admitted. The transfer queue takes a snapshot of exclusions.
    private func read(_ count: Int, observed: String?, remote: Bool, denied: Set<String>) -> Result<Clipboard.Clip?, Error> {
        func excluded(_ name: String) -> Bool { name == Bundle.main.bundleIdentifier || denied.contains(name) }
        if let observed, excluded(observed) { return .success(nil) }
        guard board.changeCount == count else { return .success(nil) }
        guard let items = board.pasteboardItems, !items.isEmpty else {
            return remote ? .failure(Clipboard.Unavailable()) : .success(nil)
        }
        guard items.allSatisfy({ Clipboard.excluded.isDisjoint(with: $0.types) }) else { return .success(nil) }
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

    private func handle(_ result: Result<Clipboard.Clip?, Error>, count: Int, source: String, created: Int,
                        transfer: Transfer?) {
        guard canRead(), board.changeCount == count else {
            if let transfer { deliver(.interrupted(transfer)) }
            return
        }
        switch result {
        case .failure(let error):
            let reason: Skip = transfer != nil && error is Clipboard.Unavailable ? .remoteUnavailable : Self.skip(error)
            deliver(.skipped(reason, transfer))
        case .success(let clip?):
            enqueue(clip, source: source, created: created, transfer: transfer)
        case .success(nil):
            if let transfer { deliver(.cancelled(transfer)) }
        }
    }

    private func startTransfer() {
        guard !reading, let target = remote, target.ready else { return }
        guard canRead(), !options.ignoreRemote else { return cancelTransfer(interrupted: true) }
        guard board.changeCount == target.count else { return } // The next poll handles the change.
        reading = true
        let denied = options.denied
        transferRead { [weak self] in
            guard let self else { return }
            let result = self.read(target.count, observed: nil, remote: true, denied: denied)
            self.queue.async {
                self.reading = false
                // Start over for a replaced or restored copy, or new exclusions.
                guard self.remote?.transfer == target.transfer, self.remote?.count == target.count, self.options.denied == denied
                else { return self.startTransfer() }
                guard self.board.changeCount == target.count else { return } // Leave it for poll().
                self.remote = nil
                self.handle(result, count: target.count, source: "Universal Clipboard", created: target.created,
                            transfer: target.transfer)
            }
        }
    }

    private func enqueue(_ clip: Clipboard.Clip, source: String, created: Int, transfer: Transfer?) {
        var clip = clip
        if let data = clip.data, queued + data.count + clip.text.utf8.count > budget {
            guard let plain = clip.plain else { return deliver(.skipped(.backlog, transfer)) }
            clip = plain
        }
        let size = (clip.data?.count ?? 0) + clip.text.utf8.count
        queued += size
        processing.async { [self] in
            // At quit there is no time for OCR: the image is kept as private instead.
            let check: (Data) throws -> String = finishLock.withLock { finishing } ? { _ in throw OCR.Failed() } : ocr
            let event = autoreleasepool { () -> Event in
                do { return .captured(try clip.request(source: source, remote: transfer != nil, created: created, ocr: check), transfer) }
                catch { return .skipped(Self.skip(error), transfer) }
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
