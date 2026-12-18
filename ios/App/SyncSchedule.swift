import Foundation

/// When sync may run next, and what to tell people about a failure. Free of
/// UI and of the system clock, so the rules are testable.
///
/// Three kinds of deadline:
/// - `notBefore`, the relay's earliest permitted time (`retryAfter`): a lower
///   bound on every sync, Sync now included. It is kept with the pairing.
/// - `retryAt`, after a failed call, from 30 seconds doubling to 15 minutes:
///   a lower bound on automatic syncs. Returning to Draupnir, pull to
///   refresh and Sync now clear it.
/// - `due` (60 seconds after a sync, half a second while the relay has
///   more) and `dirty` (2 seconds after a local change): when a sync is
///   wanted.
struct SyncSchedule: Equatable, Sendable {
    static let initialBackoff: TimeInterval = 30
    static let maximumBackoff: TimeInterval = 900
    static let maximumPause = 3600

    static func pause(_ requested: Int) -> Int { min(maximumPause, max(requested, 1)) }
    static let interval: TimeInterval = 60
    /// After a local change, so a burst of edits shares one sync.
    static let soon: TimeInterval = 2
    /// While the relay has more to send. The core paces its own requests
    /// below the relay's limit, so the next call need not wait long.
    static let continuation: TimeInterval = 0.5
    /// Another sync call holds the core's sync lock; it ends soon.
    static let busy: TimeInterval = 5

    enum Outcome: Equatable {
        case retry(Date)
        /// Retrying cannot help until the user acts.
        case stop
    }

    /// The wait after the next failure.
    private(set) var backoff = initialBackoff
    private(set) var retryAt: Date?
    private(set) var due: Date?
    private(set) var dirty: Date?
    var notBefore: Date?

    /// When the next automatic sync may start, or nil when none is wanted.
    var next: Date? {
        guard let wanted = [due, dirty, retryAt].compactMap({ $0 }).min() else { return nil }
        return [wanted, retryAt, notBefore].compactMap { $0 }.max()
    }

    /// The relay allows a sync now.
    func allowed(at now: Date) -> Bool { notBefore.map { now >= $0 } ?? true }

    /// History changed here: sync soon, within the other bounds.
    mutating func changed(at now: Date) {
        dirty = min(dirty ?? .distantFuture, now.addingTimeInterval(Self.soon))
    }

    /// Draupnir came back or someone asked: forget the failure backoff and
    /// sync now, but never before the relay allows.
    mutating func requested(at now: Date) {
        backoff = Self.initialBackoff
        retryAt = nil
        dirty = now
    }

    /// A sync starts. Changes made from now on need another one.
    mutating func started() {
        due = nil
        dirty = nil
    }

    mutating func succeeded(at now: Date, more: Bool, retryAfter: Int?) {
        backoff = Self.initialBackoff
        retryAt = nil
        notBefore = retryAfter.map { now.addingTimeInterval(TimeInterval(Self.pause($0))) }
        due = notBefore ?? now.addingTimeInterval(more ? Self.continuation : Self.interval)
    }

    mutating func failed(_ code: CoreError.Code, at now: Date) -> Outcome {
        due = nil
        if Self.stops(code) {
            retryAt = nil
            dirty = nil
            return .stop
        }
        let wait = code == .busy ? Self.busy : backoff
        if code != .busy { backoff = min(Self.maximumBackoff, backoff * 2) }
        let at = now.addingTimeInterval(wait)
        retryAt = at
        return .retry(at)
    }

    /// Failures retrying cannot fix: the relay no longer accepts this
    /// device, or history belongs to another account. `invalid` is not one
    /// of them: it is a failure of that call, such as a reply the core
    /// refused, and the stored settings were checked when they were read.
    static func stops(_ code: CoreError.Code) -> Bool {
        [.unauthorized, .accountMismatch, .updateRequired, .workerOutdated, .accountKeyMismatch].contains(code)
    }

    /// The code of a failed call. Failures outside the core, such as an
    /// unreadable Keychain item, are unclassified.
    static func code(of error: Error) -> CoreError.Code {
        (error as? CoreError)?.code ?? .error
    }

    /// What people see for a failed sync call.
    static func message(for error: Error) -> String {
        switch code(of: error) {
        case .busy:
            return "Sync is still running. Try again in a moment."
        case .unauthorized:
            return "The relay no longer accepts this device. It may have been revoked. Try again, or forget the pairing on this device and pair it again."
        case .updateRequired:
            return "This relay requires a newer Draupnir. Update the app and retry the request."
        case .workerOutdated:
            return "The sync relay needs a protocol update. Ask its operator to update it and retry the request."
        case .accountKeyMismatch:
            return "This sync key does not match the account. Check your pairing with a trusted device."
        case .accountUnverified:
            return "The relay cannot confirm this key yet. Sync a previously paired device, then try again."
        case .accountMismatch:
            return "This history belongs to a different sync account. Forget the pairing on this device before pairing with another account."
        default:
            return readable(error, otherwise: "Sync failed.")
        }
    }
}
