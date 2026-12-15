import Foundation

/// The user's deletions until the core confirms them: the latest one, in its
/// undo window, and each one already sent. Every view leaves all of them out,
/// so a deleted item never shows again while its deletion is on its way, and
/// one that fails comes back with the reason. Undo outlives the drawer.
/// Quitting sends the one in its undo window and waits for every one.
final class Deletions {
    /// Runs a request on the core's queue and calls back there.
    typealias Perform = (JSON, @escaping (Result<JSON, Error>) -> Void) -> Void

    struct Pending {
        let id: String
        let request: JSON
    }

    static let core: Perform = { request, done in Core.enqueue { done(Result { try Core.call(request) }) } }

    let undoWindow: TimeInterval
    private let perform: Perform
    private let drain: () -> Void
    private(set) var pending: Pending?
    private var timer: Timer?
    private var sent: Set<String> = []
    private let unreported = Unreported()
    /// After every change; with the core's answer when a deletion finished.
    var changed: (_ answer: Result<JSON, Error>?) -> Void = { _ in }

    init(undoWindow: TimeInterval = 5, perform: @escaping Perform = Deletions.core, drain: @escaping () -> Void = Core.drain) {
        self.undoWindow = undoWindow
        self.perform = perform
        self.drain = drain
    }

    /// The items no view shows.
    var hidden: Set<String> { pending.map { sent.union([$0.id]) } ?? sent }

    /// Delete with `request` after the undo window, ending the previous one's window now.
    func delete(id: String, request: JSON) {
        commit()
        pending = Pending(id: id, request: request)
        let timer = Timer(timeInterval: undoWindow, repeats: false) { [weak self] _ in self?.commit() }
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
        changed(nil)
    }

    /// Bring back the deletion still in its undo window.
    func undo() {
        guard pending != nil else { return }
        timer?.invalidate()
        timer = nil
        pending = nil
        changed(nil)
    }

    /// End the undo window now and send the deletion.
    func commit() {
        guard let pending else { return }
        timer?.invalidate()
        timer = nil
        self.pending = nil
        sent.insert(pending.id)
        let unreported = unreported
        perform(pending.request) { [weak self] answer in
            if case .failure(let error) = answer { unreported.add(pending.id, error) }
            DispatchQueue.main.async {
                unreported.remove(pending.id)
                self?.sent.remove(pending.id)
                self?.changed(answer)
            }
        }
        changed(nil)
    }

    static func failure(_ error: Error) -> String {
        "The item you deleted could not be deleted, so it is back. \(error.localizedDescription)"
    }

    /// Quitting: send the deletion in its undo window, wait until the core
    /// has answered every one, and return the failures not reported yet.
    func finish() -> [Error] {
        commit()
        drain()
        return unreported.all
    }
}

/// Failures recorded on the core's queue, until the main thread reports
/// them; termination reads them while the main thread waits.
private final class Unreported {
    private let lock = NSLock()
    private var failures: [String: Error] = [:]

    func add(_ id: String, _ error: Error) { lock.withLock { failures[id] = error } }
    func remove(_ id: String) { lock.withLock { failures[id] = nil } }
    var all: [Error] { lock.withLock { Array(failures.values) } }
}

/// How the menu's Delete Last names the item it is about to delete: its
/// kind, source and age, never its content.
enum LatestItem {
    static func describe(_ item: JSON, now: Date) -> String {
        let kinds = ["text": "Text", "url": "Link", "color": "Colour", "file": "Files", "png": "Image", "webp": "Image",
                     "jpeg": "Image", "html": "Rich text", "rtf": "Rich text"]
        let kind = kinds[item.string("kind")] ?? "Item"
        let source = item.string("source").isEmpty ? "" : " from \(item.string("source"))"
        let created = Date(timeIntervalSince1970: (item["created"] as? NSNumber)?.doubleValue ?? 0)
        let age = RelativeDateTimeFormatter()
        age.unitsStyle = .full
        let secret = item["private"] as? Bool == true ? " It is a possible secret, so its content is not shown." : ""
        return "\(kind)\(source), copied \(age.localizedString(for: created, relativeTo: now)).\(secret)"
    }
}
