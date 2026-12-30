import Foundation

/// Problems that stay visible in the menu (and the status item badge) until
/// their condition clears. Each source owns its entries: a new report from a
/// source replaces all of that source's entries, and an empty report clears
/// them. A system notification is raised once per new problem of the kinds
/// that need attention even when the menu is closed (docs/desktop.md).
final class Problems {
    /// Where a problem comes from, in menu order. `sync` is a sync request
    /// that failed; `syncReport` holds the conditions the last sync reported.
    /// `keychain` is a launch waiting for the unlock, apart from `history` so
    /// that waiting never replaces what the last opening reported.
    enum Source: String, CaseIterable {
        case keychain, history, paths, deletion, archive, mutation, vault, shortcut, agents, clipboard, cleanup, capture, sync, syncReport, syncKeychain, maintenance, notifications
    }

    struct Action {
        let title: String
        let perform: () -> Void
    }

    struct Problem {
        /// A core code from docs/bridge.md, or `error` for the app's own failures.
        let code: String
        let message: String
        var action: Action?

        init(code: String, message: String, action: Action? = nil) {
            self.code = code
            self.message = message
            self.action = action
        }
    }

    /// When each current problem was first seen and whether it was notified,
    /// kept across launches so a restart neither repeats nor resets anything.
    private struct Record {
        let firstSeen: Date
        var notified: Bool
    }

    private(set) var entries: [Source: [Problem]] = [:]
    private var records: [String: Record]
    private var timer: Timer?
    private let save: ([String: Any]) -> Void
    private let notify: (String) -> Void
    private let now: () -> Date
    /// Called after every change, to redraw the menu.
    var changed: () -> Void = {}

    /// `saved` is what `save` last received (a property list).
    init(saved: [String: Any]?, save: @escaping ([String: Any]) -> Void, notify: @escaping (String) -> Void,
         now: @escaping () -> Date = Date.init) {
        records = (saved ?? [:]).compactMapValues { value in
            guard let value = value as? [String: Any], let seen = value["firstSeen"] as? Date,
                  let notified = value["notified"] as? Bool else { return nil }
            return Record(firstSeen: seen, notified: notified)
        }
        self.save = save
        self.notify = notify
        self.now = now
        // Never persist free-form error messages, paths, or request fields.
        // Recreate a safe reminder. The owning service supplies fresh details.
        for key in records.keys.sorted() {
            let parts = key.split(separator: ":", maxSplits: 1)
            guard parts.count == 2, let source = Source(rawValue: String(parts[0])) else { continue }
            let code = String(parts[1])
            let summary = code == "storage_unavailable" ? "Reconnect storage to finish pending work."
                : "An earlier \(source.rawValue) problem needs attention (\(code))."
            entries[source, default: []].append(withDismiss(.init(code: code, message: summary), source))
        }
        schedule()
    }

    deinit { timer?.invalidate() }

    var all: [Problem] { Source.allCases.flatMap { entries[$0] ?? [] } }

    private func withDismiss(_ problem: Problem, _ source: Source) -> Problem {
        guard source == .notifications || source == .syncKeychain || source == .cleanup else { return problem }
        var result = problem
        result.action = .init(title: "Dismiss") { [weak self] in self?.clear(source) }
        return result
    }

    func set(_ source: Source, _ problems: [Problem]) {
        entries[source] = problems.isEmpty ? nil : problems.map { withDismiss($0, source) }
        let prefix = source.rawValue + ":"
        let previous = records.filter { $0.key.hasPrefix(prefix) }
        records = records.filter { !$0.key.hasPrefix(prefix) }
        for problem in problems {
            let key = key(source, problem)
            let continuing = source == .sync && !immediate(source, problem.code)
                ? previous.first { !immediate(source, String($0.key.dropFirst(prefix.count))) }?.value : nil
            records[key] = previous[key] ?? continuing ?? Record(firstSeen: now(), notified: false)
        }
        checkDeadlines()
        changed()
    }

    private func immediate(_ source: Source, _ code: String) -> Bool {
        ["unauthorized", "vault_unavailable", "archive_overdue"].contains(code)
            || (source == .sync && CoreError.Code(rawValue: code)?.stopsSync == true)
    }

    private func due(_ source: Source, _ problem: Problem) -> Date? {
        guard let record = records[key(source, problem)], !record.notified else { return nil }
        if immediate(source, problem.code) { return record.firstSeen }
        if source == .sync { return record.firstSeen + 6 * 3600 }
        if problem.code == "storage_unavailable" { return record.firstSeen + 24 * 3600 }
        return nil
    }

    private func schedule() {
        timer?.invalidate()
        let next = entries.flatMap { source, items in items.compactMap { due(source, $0) } }.min()
        guard let next else { return }
        let timer = Timer(timeInterval: max(0, next.timeIntervalSince(now())), repeats: false) { [weak self] _ in
            self?.checkDeadlines()
        }
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    func checkDeadlines() {
        var messages: [String] = []
        for (source, items) in entries {
            for item in items {
                guard let deadline = due(source, item), now() >= deadline else { continue }
                records[key(source, item)]?.notified = true
                messages.append(item.message)
            }
        }
        save(records.mapValues { ["firstSeen": $0.firstSeen, "notified": $0.notified] })
        schedule()
        messages.forEach(notify)
    }

    func report(_ source: Source, code: String, _ message: String, action: Action? = nil) {
        set(source, [Problem(code: code, message: message, action: action)])
    }

    func clear(_ source: Source) {
        guard entries[source] != nil else { return }
        set(source, [])
    }

    /// Problems from a core reply's `problems` array.
    static func parse(_ reply: JSON) -> [Problem] {
        (reply["problems"] as? [JSON] ?? []).map { Problem(code: $0.string("code"), message: $0.string("message")) }
    }

    private func key(_ source: Source, _ problem: Problem) -> String { "\(source.rawValue):\(problem.code)" }

}
