import Foundation

/// The user's deletions until the core confirms them: the latest one, in its
/// undo window, and each one already sent. Every view leaves all of them out,
/// so a deleted item never shows again while its deletion is on its way, and
/// one that fails comes back with the reason. Undo outlives the drawer.
/// Quitting sends the one in its undo window and waits for every one.
final class Deletions {
    /// Runs a request on the delete queue and calls back there.
    typealias Perform = (JSON, @escaping (Result<JSON, Error>) -> Void) -> Void

    struct Pending {
        let id: String
        let request: JSON
    }

    private static let queue = DispatchQueue(label: "Draupnir.delete", qos: .userInitiated)
    private static let core: Perform = { request, done in queue.async { done(Result { try Core.call(request) }) } }

    let undoWindow: TimeInterval
    private let perform: Perform
    private let drain: () -> Void
    private(set) var pending: Pending?
    private var timer: Timer?
    private var sent: [String: (Result<JSON, Error>) -> Void] = [:]
    private let unreported = Unreported()
    /// After every change; with the core's answer when a deletion finished.
    var changed: (_ answer: Result<JSON, Error>?) -> Void = { _ in }

    convenience init() {
        self.init(undoWindow: 5, perform: Self.core, drain: { Deletions.queue.sync {} })
    }

    init(undoWindow: TimeInterval, perform: @escaping Perform, drain: @escaping () -> Void) {
        self.undoWindow = undoWindow
        self.perform = perform
        self.drain = drain
    }

    /// The items no view shows.
    var hidden: Set<String> {
        var ids = Set(sent.keys)
        if let pending { ids.insert(pending.id) }
        return ids
    }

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
        send(id: pending.id, request: pending.request) { [weak self] answer in
            if pending.request.string("op") == "delete", case .failure(let error) = answer, error.coreCode == .notFound {
                // Already gone from history during Undo. Reload without
                // announcing a new deletion or scheduling sync.
                self?.changed(.success([:]))
            } else {
                self?.changed(answer)
            }
        }
    }

    /// Already confirmed archive deletions skip undo. All sends share the quit drain.
    func send(id: String, request: JSON, then: @escaping (Result<JSON, Error>) -> Void) {
        guard sent[id] == nil else { return }
        sent[id] = then
        let unreported = unreported
        perform(request) { [weak self] answer in
            unreported.add(id, answer)
            DispatchQueue.main.async { self?.report() }
        }
        changed(nil)
    }

    private func report() {
        // Remove each answer before presenting it. An alert can run another
        // main-loop turn, including a quit, before this method returns.
        while let (id, answer) = unreported.take() {
            let completion = sent.removeValue(forKey: id)
            completion?(answer)
        }
    }

    static func failure(_ error: Error) -> String {
        "Could not confirm deletion. \(error.localizedDescription)"
    }

    func finish() {
        commit()
        drain()
        report()
    }
}

/// Results shared between the deletion queue and the main thread.
private final class Unreported {
    private let lock = NSLock()
    private var results: [(String, Result<JSON, Error>)] = []

    func add(_ id: String, _ result: Result<JSON, Error>) { lock.withLock { results.append((id, result)) } }
    func take() -> (String, Result<JSON, Error>)? { lock.withLock { results.isEmpty ? nil : results.removeFirst() } }
}

/// How the menu's Delete Last names the item it is about to delete: its
/// kind, source and age, never its content.
enum LatestItem {
    static func first(excluding hidden: Set<String>, limit: Int = 100, call: (JSON) throws -> JSON = Core.call) throws -> JSON? {
        var before: JSON?
        while true {
            let reply = try call(DrawerTab.all.list(query: "", before: before, limit: limit))
            guard let items = reply["items"] as? [JSON] else { throw Failure("Invalid history reply.") }
            if let item = items.first(where: { $0["private"] as? Bool == false && !hidden.contains($0.string("id")) }) {
                return item
            }
            guard items.count == limit, let last = items.last else { return nil }
            let id = try last.required("id")
            guard let created = last["created"], id != before?.string("id") else { throw Failure("History changed. Try again.") }
            before = ["id": id, "created": created]
        }
    }

    static func describe(_ item: JSON, now: Date) -> String {
        let kinds = ["text": "Text", "url": "Link", "color": "Colour", "file": "Files", "png": "Image", "webp": "Image",
                     "jpeg": "Image", "html": "Rich text", "rtf": "Rich text"]
        let kind = kinds[item.string("kind")] ?? "Item"
        let source = item.string("source").isEmpty ? "" : " from \(item.string("source"))"
        let created = Date(timeIntervalSince1970: (item["created"] as? NSNumber)?.doubleValue ?? 0)
        let age = RelativeDateTimeFormatter()
        age.unitsStyle = .full
        return "\(kind)\(source), copied \(age.localizedString(for: created, relativeTo: now))."
    }
}
