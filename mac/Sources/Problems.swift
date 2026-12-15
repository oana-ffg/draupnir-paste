import Foundation

/// Problems that stay visible in the menu (and the status item badge) until
/// their condition clears. Each source owns its entries: a new report from a
/// source replaces all of that source's entries, and an empty report clears
/// them. A system notification is raised once per new problem of the kinds
/// that need attention even when the menu is closed (docs/desktop.md).
final class Problems {
    /// Where a problem comes from, in menu order. `sync` is a sync request
    /// that failed; `syncReport` holds the conditions the last sync reported.
    enum Source: String, CaseIterable {
        case history, paths, vault, shortcut, agents, clipboard, capture, sync, syncReport, maintenance, notifications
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
    }

    var all: [Problem] { Source.allCases.flatMap { entries[$0] ?? [] } }

    func set(_ source: Source, _ problems: [Problem]) {
        entries[source] = problems.isEmpty ? nil : problems
        let current = Set(problems.map { key(source, $0) })
        records = records.filter { !$0.key.hasPrefix(source.rawValue + ":") || current.contains($0.key) }
        for problem in problems {
            let key = key(source, problem)
            var record = records[key] ?? Record(firstSeen: now(), notified: false)
            if !record.notified, urgent(source, problem, since: record.firstSeen) {
                record.notified = true
                notify(problem.message)
            }
            records[key] = record
        }
        save(records.mapValues { ["firstSeen": $0.firstSeen, "notified": $0.notified] })
        changed()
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

    private func urgent(_ source: Source, _ problem: Problem, since: Date) -> Bool {
        let age = now().timeIntervalSince(since)
        switch (source, problem.code) {
        case (_, "unauthorized"), (_, "vault_unavailable"), (_, "archive_overdue"): return true
        case (_, "storage_unavailable"): return age > 24 * 3600
        case (.sync, _): return age > 6 * 3600
        default: return false
        }
    }
}
