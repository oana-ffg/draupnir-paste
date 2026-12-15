import Foundation

/// When to sync next, from the outcome of the last sync, and what to tell
/// people about a failure. Free of UI, so the rules are testable.
struct SyncSchedule: Equatable, Sendable {
    static let initialBackoff: TimeInterval = 30
    static let maximumBackoff: TimeInterval = 900
    static let interval: TimeInterval = 60
    /// While the relay has more to send.
    static let more: TimeInterval = 2
    /// Another sync call holds the core's sync lock; it ends soon.
    static let busy: TimeInterval = 5

    enum Next: Equatable {
        case after(TimeInterval)
        /// Retrying cannot help until the user acts.
        case stop
    }

    /// The wait after the next ordinary failure.
    private(set) var backoff = initialBackoff
    /// Why sync stopped, until the user acts or a sync succeeds.
    private(set) var stopped: CoreError.Code?

    /// After a failure, syncs wait for the backoff instead of local changes.
    var backingOff: Bool { backoff > Self.initialBackoff }

    /// A sync went through. `retryAfter` is the relay's request to slow down.
    mutating func succeeded(more: Bool, retryAfter: Int?) -> TimeInterval {
        reset()
        if let retryAfter { return TimeInterval(max(retryAfter, 1)) }
        return more ? Self.more : Self.interval
    }

    mutating func failed(_ code: CoreError.Code) -> Next {
        switch code {
        case .busy:
            return .after(Self.busy)
        case .unauthorized, .accountMismatch, .invalid:
            stopped = code
            return .stop
        default:
            let wait = backoff
            backoff = min(Self.maximumBackoff, backoff * 2)
            return .after(wait)
        }
    }

    /// The user asked to sync, or the app came back: try now, whatever the backoff.
    mutating func reset() {
        backoff = Self.initialBackoff
        stopped = nil
    }

    /// The code of a failed sync call. Failures outside the core, such as an
    /// unreadable Keychain item, are unclassified.
    static func code(of error: Error) -> CoreError.Code {
        (error as? CoreError)?.code ?? .error
    }

    /// What people see for a failed sync call. Nil when it needs no mention
    /// because it resolves itself.
    static func message(for error: Error) -> String? {
        switch code(of: error) {
        case .busy:
            return nil
        case .unauthorized:
            return "This device was revoked, or the relay no longer accepts it. Forget the pairing on this device, then pair it again."
        case .accountMismatch:
            return "This history belongs to a different sync account. Forget the pairing on this device before pairing with another account."
        case .invalid:
            return "The saved sync settings are not valid. Forget the pairing on this device, then pair it again."
        default:
            return (error as? CoreError)?.message ?? (error as? Problem)?.message ?? "Sync failed."
        }
    }
}
