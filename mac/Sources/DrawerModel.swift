import Foundation

/// The drawer's tabs, in the order every desktop shows them (docs/desktop.md).
enum DrawerTab: Hashable {
    case all, pinned, board(String), staged, `private`, vault, archive, activity

    static func tabs(labels: [String]) -> [DrawerTab] {
        [.all, .pinned] + labels.map(DrawerTab.board) + [.staged, .private, .vault, .archive, .activity]
    }

    var title: String {
        switch self {
        case .all: "All"
        case .pinned: "Pinned"
        case .board(let label): "• " + label
        case .staged: "Staged"
        case .private: "Private"
        case .vault: "Vault"
        case .archive: "Archive"
        case .activity: "Activity"
        }
    }

    /// The `list` board of the tabs that page through history.
    var board: String? {
        switch self {
        case .all: "all"
        case .pinned: "pinned"
        case .board: "all"
        case .staged: "staged"
        case .private: "private"
        case .vault, .archive, .activity: nil
        }
    }

    func list(query: String, before: JSON?, limit: Int) -> JSON {
        var request: JSON = ["op": "list", "board": board ?? "all", "query": self == .private ? "" : query, "limit": limit]
        if case .board(let label) = self { request["label"] = label }
        if let before { request["before"] = before }
        return request
    }

    /// Pinned and the boards offer New Prefill…; the board is its default label.
    var prefill: (label: String, offered: Bool) {
        switch self {
        case .pinned: ("", true)
        case .board(let label): (label, true)
        default: ("", false)
        }
    }

    /// The tab `step` places away, wrapping around (⌘[ and ⌘]).
    func moved(_ step: Int, in tabs: [DrawerTab]) -> DrawerTab {
        guard let index = tabs.firstIndex(of: self) else { return tabs.first ?? .all }
        return tabs[((index + step) % tabs.count + tabs.count) % tabs.count]
    }
}

/// "Loading older items…" in the card strip while a newest-first catch-up
/// runs. It marks where clips may still arrive. Cards above it stay put, and
/// what arrives below it fills in while the drawer is open.
enum LoadingRow {
    static let text = "Loading older items…"

    /// The index of the card the row goes before in `items` (a page, newest
    /// first), `items.count` for after the last card, or nil when the row is
    /// not on this page. `more`: another page follows. Private clips never
    /// sync, so nothing can be missing from that tab.
    static func position(_ loading: SyncReport.Loading?, tab: DrawerTab, items: [JSON], more: Bool) -> Int? {
        switch tab {
        case .all, .pinned, .board, .staged: break
        case .private, .vault, .archive, .activity: return nil
        }
        guard let loading else { return nil }
        guard let until = loading.until else { return 0 }
        if let index = items.firstIndex(where: { created($0) <= until }) { return index }
        // Older clips are on a later page; the row shows there.
        return more ? nil : items.count
    }

    /// The page to show after loading it again as `fresh`: the first `kept`
    /// of `current` exactly as they are, then what `fresh` lists after the
    /// lowest kept card it still holds (or the whole of `fresh` when it holds
    /// none). Fresh items that would land above or between kept cards wait for
    /// the next full load, even when a repeated copy moved a kept card to the
    /// top, so no card above the row ever moves.
    static func splice(_ fresh: [JSON], into current: [JSON], kept: Int) -> [JSON] {
        let above = Array(current.prefix(kept)), ids = Set(above.map { $0.string("id") })
        let anchor = above.compactMap { card in fresh.firstIndex { $0.string("id") == card.string("id") } }.max()
        let below = fresh[(anchor.map { $0 + 1 } ?? 0)...].filter { !ids.contains($0.string("id")) }
        return above + below
    }

    private static func created(_ item: JSON) -> TimeInterval { (item["created"] as? NSNumber)?.doubleValue ?? 0 }
}

/// A drawer-local gesture. Nothing is written to a drag pasteboard.
struct LabelDrag {
    let id: String

    init?(_ clip: JSON, from tab: DrawerTab) {
        guard ClipRules.canEdit(clip, in: tab) else { return nil }
        id = clip.string("id")
    }

    func request(for clip: JSON, onto tab: DrawerTab) -> JSON? {
        guard clip.string("id") == id, case .board(let label) = tab,
              !label.utf8.elementsEqual(clip.string("label").utf8) else { return nil }
        return ClipRules.edit(id: id, pinned: clip["pinned"] as? Bool == true, label: label)
    }
}

/// What the drawer may do with a clip.
enum ClipRules {
    static func canEdit(_ clip: JSON, in tab: DrawerTab) -> Bool {
        switch tab {
        case .all, .pinned, .board, .staged:
            return !clip.string("id").isEmpty && clip["private"] as? Bool != true
        case .private, .vault, .archive, .activity: return false
        }
    }

    static func edit(id: String, pinned: Bool, label: String) -> JSON {
        ["op": "edit", "id": id, "pinned": pinned, "label": label]
    }

    static func canSend(_ clip: JSON) -> Bool { clip["grantable"] as? Bool == true }

    /// New Prefill…: text the user types, kept as a clip with an optional
    /// board label and pinned unless they say otherwise.
    static func prefill(text: String, label: String, pinned: Bool) throws -> JSON {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { throw Failure("Type the text to keep.") }
        var request: JSON = ["op": "capture", "kind": "text", "text": text, "source": "Draupnir", "pinned": pinned]
        let label = label.trimmingCharacters(in: .whitespacesAndNewlines)
        if !label.isEmpty { request["label"] = label }
        return request
    }
}

/// The archive operations the drawer uses (docs/bridge.md, "Archive"). Their
/// request and reply shapes live here only, so a change in the core is a
/// one-place fix.
enum ArchiveIndex {
    struct Page {
        let items: [JSON]
        /// Another page follows.
        let more: Bool
        /// Older files not indexed yet, files skipped, or the archive drive not connected.
        let problems: [Problems.Problem]

        /// What the drawer says about the search. It reads the index in the
        /// database, so it works without the archive drive; restoring waits for it.
        var notes: [String] {
            problems.map { $0.code == CoreError.Code.storageUnavailable.rawValue
                ? "Archive storage is not connected. Restoring waits until it is." : $0.message }
        }
    }

    /// Newest first, `limit` items starting after `before`.
    static func search(query: String, before: JSON?, limit: Int) throws -> Page {
        var request: JSON = ["op": "archiveSearch", "limit": limit + 1]
        if !query.isEmpty { request["query"] = query }
        if let before { request["before"] = before }
        return try page(Core.call(request), limit: limit)
    }

    static func page(_ reply: JSON, limit: Int) throws -> Page {
        guard let items = reply["items"] as? [JSON], reply["problems"] is [JSON],
              items.allSatisfy({ !$0.string("id").isEmpty }) else { throw Failure("Invalid archive reply") }
        return Page(items: Array(items.prefix(limit)), more: items.count > limit, problems: Problems.parse(reply))
    }

    /// Bring an archived item back into history. The reply is a capture's:
    /// the history ID and the class it was restored as.
    static func restore(_ id: String) throws -> JSON {
        let reply = try Core.call(["op": "archiveRestore", "id": id])
        _ = try reply.required("id")
        return reply
    }

    /// Delete an archived item here and on every synced device.
    static func deleteRequest(_ id: String) -> JSON { ["op": "archiveDelete", "id": id] }

    static func deletionProblems(_ reply: JSON) throws -> [Problems.Problem] {
        guard reply["problems"] is [JSON] else { throw Failure("Invalid archive reply") }
        return Problems.parse(reply)
    }
}

/// The Activity tab's tables: every field is untrusted plain text from agents.
enum ActivityRows {
    static let auditColumns = ["Time", "Agent", "Operation", "Purpose", "Item", "Outcome"]
    static let slotColumns = ["Slot", "Agent", "Purpose", "Size", "Expires"]

    static func audit(_ entry: JSON, now: Date) -> [String] {
        let outcome = entry.string("outcome")
        let status: String
        if entry.string("op") == "paste-once", outcome == "ok" {
            switch entry.string("delivery") {
            case "delivered": status = "Read observed"
            case "not_requested": status = "No read observed"
            case "refused": status = "Refused • " + entry.string("code")
            default: status = "Approved • no report"
            }
        } else {
            status = outcome.isEmpty ? "Running" : outcome == "ok" ? "OK" : outcome
        }
        return [time(entry["created"], now: now),
                entry.string("agent").isEmpty ? "Draupnir" : entry.string("agent"),
                entry.string("op"), entry.string("purpose"), entry.string("item"),
                status]
    }

    static func slot(_ entry: JSON, now: Date) -> [String] {
        let size = ByteCountFormatter.string(fromByteCount: Int64((entry["bytes"] as? NSNumber)?.intValue ?? 0),
                                             countStyle: .file)
        return [entry.string("name"), entry.string("agent"), entry.string("purpose"), size,
                time(entry["expires"], now: now)]
    }

    private static func time(_ value: Any?, now: Date) -> String {
        guard let seconds = value as? NSNumber else { return "" }
        let formatter = RelativeDateTimeFormatter()
        formatter.unitsStyle = .abbreviated
        return formatter.localizedString(for: Date(timeIntervalSince1970: seconds.doubleValue), relativeTo: now)
    }
}

/// Return repeats the precise action that prompted the warning, even when
/// a numbered shortcut or context menu chose a different card.
struct PasteIntent: Equatable {
    let id: String
    let mode: String
    let target: String
    let concealed: Bool
}

struct PasteWarning {
    let intent: PasteIntent
    let generation: Int
    let reason: ClipboardSnapshot.Unrestorable

    func accepts(_ choice: PasteIntent, _ snapshot: ClipboardSnapshot) -> Bool {
        intent == choice && generation == snapshot.changeCount && reason == snapshot.unrestorable
    }
}
