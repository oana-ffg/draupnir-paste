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
    }

    enum Event {
        /// A capture request, delivered on the processing queue in copy order.
        case captured([String: Any])
        case skipped(Skip)
        /// Whether Draupnir may read the clipboard changed.
        case access(ClipboardAccess)
    }

    /// The most image data waiting to be saved; text is never dropped.
    static let budget = 256 * 1024 * 1024

    private let board: NSPasteboard
    private let queue: DispatchQueue
    private let processing = DispatchQueue(label: "Draupnir.capture", qos: .utility)
    private let origin: () -> Origin
    private let fullscreen: () -> Bool
    private let secureInput: () -> Bool
    private let access: (NSPasteboard) -> ClipboardAccess
    private let ocr: (Data) throws -> String
    private let deliver: (Event) -> Void
    private let budget: Int
    private let remoteDelay: DispatchTimeInterval

    // Only on `queue`.
    var options = Options()
    private var lastChange: Int?
    private var lastAccess: ClipboardAccess?
    private var queued = 0

    /// `secureInput`: whether secure event input is on (a password field, or
    /// Secure Keyboard Entry in a terminal); nothing is captured meanwhile.
    init(board: NSPasteboard, queue: DispatchQueue, origin: @escaping () -> Origin, fullscreen: @escaping () -> Bool,
         secureInput: @escaping () -> Bool = { IsSecureEventInputEnabled() },
         access: @escaping (NSPasteboard) -> ClipboardAccess = ClipboardAccess.of, ocr: @escaping (Data) throws -> String,
         budget: Int = budget, remoteDelay: DispatchTimeInterval = .milliseconds(450), deliver: @escaping (Event) -> Void) {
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
        lastChange = count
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
            queue.asyncAfter(deadline: .now() + remoteDelay) { [weak self] in
                self?.read(count, from: nil, source: "Universal Clipboard", created: created, remote: true)
            }
            return
        }
        let app = origin()
        read(count, from: app.bundle, source: app.name ?? "Clipboard", created: created, remote: false)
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
    private func admit(observed: String?, remote: Bool) -> Admission {
        guard let items = board.pasteboardItems,
              items.allSatisfy({ Clipboard.excluded.isDisjoint(with: $0.types) }) else { return .excluded }
        // The first data read, after the marker check. An empty marker names nobody.
        let marked = board.string(forType: .source)
        let named = [observed, marked].compactMap { $0?.isEmpty == false ? $0 : nil }
        if named.contains(where: { $0 == Bundle.main.bundleIdentifier || options.denied.contains($0) }) { return .excluded }
        // Universal Clipboard copies come from another device, not an app here.
        if named.isEmpty && !remote && !options.denied.isEmpty { return .unknown }
        return .allowed
    }

    private func read(_ count: Int, from bundle: String?, source: String, created: Int, remote: Bool) {
        guard board.changeCount == count, !options.paused, !(remote && options.ignoreRemote) else { return }
        // A deferred read is judged again when it happens.
        if remote && paused() { return }
        switch admit(observed: bundle, remote: remote) {
        case .excluded: return
        case .unknown: return deliver(.skipped(.unknownOrigin))
        case .allowed: break
        }
        let clip: Clipboard.Clip?
        do { clip = try Clipboard.read(board) } catch {
            // A copy replaced while it was read is not lost: the newer one is read next.
            if board.changeCount == count { deliver(.skipped(Self.skip(error))) }
            return
        }
        guard board.changeCount == count, let clip else { return }
        enqueue(clip, source: source, created: created, remote: remote)
    }

    private func enqueue(_ clip: Clipboard.Clip, source: String, created: Int, remote: Bool) {
        var clip = clip
        if let data = clip.data, queued + data.count > budget {
            guard let plain = clip.plain else { return deliver(.skipped(.backlog)) }
            clip = plain
        }
        let size = clip.data?.count ?? 0
        queued += size
        processing.async { [self] in
            let event = autoreleasepool { () -> Event in
                do { return .captured(try clip.request(source: source, remote: remote, created: created, ocr: ocr)) }
                catch { return .skipped(Self.skip(error)) }
            }
            deliver(event)
            queue.async { self.queued -= size }
        }
    }

    private static func skip(_ error: Error) -> Skip {
        switch error {
        case Images.Failure.tooLarge: return .tooLarge
        case is Clipboard.Unsupported: return .unsupported
        default: return .unreadable
        }
    }
}
