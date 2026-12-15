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
        /// A Universal Clipboard transfer did not finish within its time limit.
        case remoteTimeout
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
    private let processing = DispatchQueue(label: "Draupnir.capture", qos: .utility)
    /// Universal Clipboard reads wait for the network here, never on `queue`.
    private let transfers = DispatchQueue(label: "Draupnir.remote", qos: .utility)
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
    var options = Options()
    private var lastChange: Int?
    private var lastAccess: ClipboardAccess?
    private var queued = 0
    /// The latest Universal Clipboard copy still to be read.
    private var remote: (count: Int, created: Int)?
    /// The one transfer under way. A read cannot be cancelled, so the next
    /// waits until it returns, even after it timed out.
    private var transfer: (id: Int, timedOut: Bool)?
    private var transferCount = 0

    /// Set at quit: images still waiting are kept as private without OCR.
    private let finishLock = NSLock()
    private var finishing = false

    /// `secureInput`: whether secure event input is on (a password field, or
    /// Secure Keyboard Entry in a terminal); nothing is captured meanwhile.
    init(board: NSPasteboard, queue: DispatchQueue, origin: @escaping () -> Origin, fullscreen: @escaping () -> Bool,
         secureInput: @escaping () -> Bool = { IsSecureEventInputEnabled() },
         access: @escaping (NSPasteboard) -> ClipboardAccess = ClipboardAccess.of, ocr: @escaping (Data) throws -> String,
         budget: Int = budget, remoteDelay: DispatchTimeInterval = .milliseconds(450),
         remoteTimeout: DispatchTimeInterval = .seconds(3), deliver: @escaping (Event) -> Void) {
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
    }

    /// Run a paste on `queue`. A copy not seen yet is captured before the
    /// paste replaces it, the generations Draupnir produces are not captured,
    /// and a Universal Clipboard copy waiting to be read follows the clipboard
    /// to the generation that restores it. Polling cannot see copies that came
    /// and went between two polls.
    func pasting<T>(_ paste: (_ changed: (Paste.Change) -> Void) throws -> T) rethrows -> T {
        dispatchPrecondition(condition: .onQueue(queue))
        poll()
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
            remote = (count, created)
            queue.asyncAfter(deadline: .now() + remoteDelay) { [weak self] in self?.startTransfer() }
            return
        }
        let app = origin()
        switch admit(observed: app.bundle, remote: false, denied: options.denied) {
        case .excluded: return
        case .unknown: return deliver(.skipped(.unknownOrigin))
        case .allowed: break
        }
        handle(Result { try Clipboard.read(board) }, count: count, source: app.name ?? "Clipboard", created: created,
               remote: false)
    }

    /// Not kept for now, by design and quietly: while secure input is on, or
    /// in full screen when the user asked for that pause.
    private func paused() -> Bool {
        secureInput() || (options.suspendFullscreen && fullscreen())
    }

    private enum Admission { case allowed, excluded, unknown }

    /// Whether the copy may be kept, from its markers' names and both
    /// identities of its app, before any of its data is read: marked copies,
    /// Draupnir's own and excluded apps' copies are skipped quietly.
    /// Callable off `queue`, so it takes the exclusions as an argument.
    private func admit(observed: String?, remote: Bool, denied: Set<String>) -> Admission {
        guard let items = board.pasteboardItems,
              items.allSatisfy({ Clipboard.excluded.isDisjoint(with: $0.types) }) else { return .excluded }
        // The first data read, after the marker check. An empty marker names nobody.
        let marked = board.string(forType: .source)
        let named = [observed, marked].compactMap { $0?.isEmpty == false ? $0 : nil }
        if named.contains(where: { $0 == Bundle.main.bundleIdentifier || denied.contains($0) }) { return .excluded }
        // Universal Clipboard copies come from another device, not an app here.
        if named.isEmpty && !remote && !denied.isEmpty { return .unknown }
        return .allowed
    }

    /// A read of copy `count`, judged once the clipboard is known to still hold it.
    private func handle(_ result: Result<Clipboard.Clip?, Error>, count: Int, source: String, created: Int, remote: Bool) {
        // A copy replaced while it was read is not lost: the newer one is read next.
        guard board.changeCount == count else { return }
        switch result {
        case .failure(let error): deliver(.skipped(Self.skip(error)))
        case .success(let clip): if let clip { enqueue(clip, source: source, created: created, remote: remote) }
        }
    }

    /// Read the latest Universal Clipboard copy off `queue`, one transfer at a
    /// time, with a hard time limit. A result is kept only when the clipboard
    /// held that copy for the whole read and still does; a late one is dropped.
    private func startTransfer() {
        guard transfer == nil, let target = remote else { return }
        // A deferred read is judged again when it happens.
        guard board.changeCount == target.count, !options.paused, !options.ignoreRemote, !paused() else {
            remote = nil
            return
        }
        transferCount += 1
        let id = transferCount, denied = options.denied
        transfer = (id, false)
        queue.asyncAfter(deadline: .now() + remoteTimeout) { [weak self] in
            guard let self, self.transfer?.id == id, self.transfer?.timedOut == false else { return }
            self.transfer?.timedOut = true
            if self.remote?.count == target.count { self.remote = nil }
            self.deliver(.skipped(.remoteTimeout))
        }
        transfers.async { [weak self] in
            guard let self else { return }
            let before = self.board.changeCount
            let result: Result<Clipboard.Clip?, Error>
            switch self.admit(observed: nil, remote: true, denied: denied) {
            case .allowed: result = Result { try Clipboard.read(self.board) }
            case .excluded, .unknown: result = .success(nil)
            }
            let held = self.board.changeCount == before ? before : nil
            self.queue.async { self.finishTransfer(id, result, held: held) }
        }
    }

    /// `held`: the generation the clipboard held for the whole read, if it did not change.
    private func finishTransfer(_ id: Int, _ result: Result<Clipboard.Clip?, Error>, held: Int?) {
        guard let finished = transfer, finished.id == id else { return }
        transfer = nil
        // A newer copy, or this one again after the read saw another generation.
        defer { if remote != nil { startTransfer() } }
        guard !finished.timedOut, let target = remote, held == target.count, !options.paused, !options.ignoreRemote
        else { return }
        remote = nil
        handle(result, count: target.count, source: "Universal Clipboard", created: target.created, remote: true)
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
        case Images.Failure.tooLarge: return .tooLarge
        case is Clipboard.Unsupported: return .unsupported
        default: return .unreadable
        }
    }
}
