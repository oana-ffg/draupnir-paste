import Foundation

/// A `sync` reply (docs/bridge.md, "Sync"), as the Problems list and the
/// sync schedule use it.
struct SyncReport {
    /// The relay deletes items without a preservation receipt this long after they fall due.
    static let grace: TimeInterval = 14 * 86400
    /// After history changed here or during a sync, so a burst of changes goes out together.
    static let soon: TimeInterval = 2
    /// While the reply says `more`. The core paces its own requests below the
    /// relay's rate limit, so a short pause between calls is enough.
    static let continuation: TimeInterval = 0.5
    static let interval: TimeInterval = 60

    /// What a newest-first catch-up has yet to bring, for the drawer's loading row.
    struct Loading: Equatable {
        /// Clips created at or before this (Unix seconds) may still be arriving, and some
        /// from the day after it may still complete; later ones are here. Nil while
        /// nothing of the gap has arrived, so any clip may still be missing.
        let until: TimeInterval?
    }

    let problems: [Problems.Problem]
    let more: Bool
    /// The relay asked for a pause of this many seconds.
    let retryAfter: TimeInterval?
    /// Nil when nothing is missing.
    let loading: Loading?

    init(_ reply: JSON, now: Date) throws {
        guard let more = reply["more"] as? Bool, reply["problems"] is [JSON], reply["quarantined"] is NSNumber
        else { throw Failure("Invalid sync reply") }
        // The relay's clock decides when its grace period ends.
        let time = (reply["serverTime"] as? NSNumber).map { Date(timeIntervalSince1970: $0.doubleValue) } ?? now
        var problems = Problems.parse(reply).map { problem -> Problems.Problem in
            if problem.code == "attachment_unreadable" {
                return .init(code: problem.code, message: "An upload or archive receipt could not be prepared. "
                             + "Check storage access. Each affected item retries independently.")
            }
            if problem.code == "transfer_failed" {
                return .init(code: problem.code, message: "An attachment download failed. Each affected download "
                             + "retries independently, with up to 64 minutes between attempts.")
            }
            guard problem.code == "archive_overdue", let since = reply["overdueSince"] as? NSNumber else { return problem }
            let days = Self.daysLeft(overdueSince: Date(timeIntervalSince1970: since.doubleValue), now: time)
            return Problems.Problem(code: problem.code, message: Self.overdue(daysLeft: days))
        }
        retryAfter = (reply["retryAfter"] as? NSNumber)?.doubleValue
        if let retryAfter {
            let minutes = max(1, Int((retryAfter / 60).rounded(.up)))
            problems.append(.init(code: "rate_limited", message: "The relay asked Draupnir to slow down. "
                                  + "Sync continues in about \(minutes) minute\(minutes == 1 ? "" : "s")."))
        }
        self.problems = problems
        self.more = more
        loading = try Self.loading(reply["loading"])
    }

    private static func loading(_ value: Any?) throws -> Loading? {
        guard let value else { return nil }
        guard let fields = value as? JSON else { throw Failure("Invalid sync reply") }
        guard let until = fields["until"] else { return Loading(until: nil) }
        guard let seconds = until as? NSNumber else { throw Failure("Invalid sync reply") }
        return Loading(until: seconds.doubleValue)
    }

    /// When to sync next: when the relay allows, shortly while there is
    /// more, soon when history changed during this sync, otherwise after the interval.
    func delay(changedMeanwhile: Bool) -> TimeInterval {
        retryAfter ?? (more ? Self.continuation : changedMeanwhile ? Self.soon : Self.interval)
    }

    /// Whole days until the relay deletes the oldest unconfirmed item, never negative.
    static func daysLeft(overdueSince: Date, now: Date) -> Int {
        let left = overdueSince.addingTimeInterval(grace).timeIntervalSince(now)
        return max(0, Int((left / 86400).rounded(.up)))
    }

    static func overdue(daysLeft: Int) -> String {
        let when: String
        switch daysLeft {
        case 0: when = "from today"
        case 1: when = "in 1 day"
        default: when = "in \(daysLeft) days"
        }
        return "The archiving device has not confirmed synced items. The relay starts deleting unconfirmed items "
            + "\(when). Open Draupnir on the device that keeps the archive."
    }
}

/// One entry of the `devices` reply.
struct SyncDevice: Equatable {
    let id: String
    let label: String?
    let created: Date?
    let lastSeen: Date?
    /// This Mac.
    let current: Bool

    init(_ item: JSON) throws {
        guard let id = item["id"] as? String, !id.isEmpty, let current = item["current"] as? Bool
        else { throw Failure("Invalid device list") }
        func date(_ key: String) -> Date? { (item[key] as? NSNumber).map { Date(timeIntervalSince1970: $0.doubleValue) } }
        self.id = id
        // Null when unnamed, unreadable, or registered before devices had labels.
        label = (item["label"] as? String).flatMap { $0.isEmpty ? nil : $0 }
        created = date("created")
        lastSeen = date("lastSeen")
        self.current = current
    }

    /// This Mac first, then the most recently seen.
    static func list(_ reply: JSON) throws -> [SyncDevice] {
        guard let items = reply["items"] as? [JSON] else { throw Failure("Invalid device list") }
        return try items.map(SyncDevice.init).sorted { a, b in
            if a.current != b.current { return a.current }
            return (a.lastSeen ?? .distantPast) > (b.lastSeen ?? .distantPast)
        }
    }

    var name: String { (label ?? "Unnamed device") + (current ? " (this Mac)" : "") }

    /// The start of the device id: enough to tell two devices with the same name apart.
    var shortID: String { String(id.prefix(8)) }

    var revokeTitle: String { current ? "Revoke this Mac (\(shortID))?" : "Revoke \(label ?? "Unnamed device") (\(shortID))?" }

    var revokeMessage: String {
        current ? "This Mac stops syncing and forgets the pairing. Its local history stays. "
            + "To sync again, pair it with a new code from another device."
            : "It can no longer sync with your history. What it already downloaded stays on it."
    }

    /// The relay records the last contact to the hour.
    func seen(now: Date) -> String {
        guard let lastSeen else { return "Last seen: not recorded" }
        if now.timeIntervalSince(lastSeen) < 3600 { return "Last seen within the hour" }
        let age = RelativeDateTimeFormatter()
        age.unitsStyle = .full
        return "Last seen " + age.localizedString(for: lastSeen, relativeTo: now)
    }
}

/// What a person pastes to join: a one-time pairing code or, from a recovery
/// copy or an earlier version, a full configuration. Both are compact JSON
/// naming the relay; the core checks the rest.
enum Pairing {
    /// The relay's HTTPS origin, to confirm before joining.
    static func endpoint(of text: String) throws -> String {
        let invalid = Failure("This is not a Draupnir pairing code. Copy the whole code from the other device.")
        guard text.utf8.count <= 4096,
              let info = try? JSONSerialization.jsonObject(with: Data(text.utf8)) as? JSON,
              let url = info["url"] as? String, info["root"] is String,
              info["ticket"] is String || info["token"] is String else { throw invalid }
        guard let parts = URLComponents(string: url), parts.scheme == "https", parts.host?.isEmpty == false,
              parts.user == nil, parts.password == nil, parts.query == nil, parts.fragment == nil,
              ["", "/"].contains(parts.path) else {
            throw Failure("The pairing code names a relay that is not an HTTPS address.")
        }
        return url
    }

    /// The device id in a stored configuration, for enrolling it on the relay.
    static func device(of config: String) throws -> String {
        guard let info = try? JSONSerialization.jsonObject(with: Data(config.utf8)) as? JSON,
              let device = info["deviceId"] as? String, !device.isEmpty else { throw Failure("The stored sync configuration has no device id.") }
        return device
    }

    /// Minutes and seconds left, for the pairing code's countdown.
    static func countdown(_ seconds: TimeInterval) -> String {
        let left = max(0, Int(seconds.rounded(.down)))
        return String(format: "%d:%02d", left / 60, left % 60)
    }
}
