import Foundation

/// The core's sync lock is shared by sync, join, device operations and
/// forgetAccount. Serialize entire transitions, including Keychain changes,
/// but accept dirty signals even while a blocking core call is in progress.
actor SyncCoordinator {
    struct DeviceList: Equatable, Sendable {
        var items: [Device] = []
        var failure: String?
        var confirmed = false
    }

    enum Trigger { case automatic, background, user }
    enum Outcome { case skipped, succeeded, failed }

    enum StorageAccess { case unavailable, damagedJournal, damagedCredential, loaded }

    struct Status: Sendable {
        var access = StorageAccess.unavailable
        var loaded: Bool { access == .loaded }
        var canForget: Bool { access != .unavailable }
        var account: Account?
        var enabled = false
        var unreadable: String?
        var pending: SyncJournal.Pending?
        var pendingFailure: String?
        var notice: String?
        var stop: SyncFailure?
        var failure: SyncFailure?
        var notBefore: Date?
        var retryAt: Date?
        var health: [CoreProblem] = []
        var lastSynced: Date?
        var more = false
        /// Older history is still arriving; see `SyncReply.Loading`.
        var loading: SyncReply.Loading?
        var devices: DeviceList?

        var canCheckDevices: Bool {
            guard let stop else { return true }
            return !enabled && [CoreError.Code.workerOutdated.rawValue, CoreError.Code.updateRequired.rawValue]
                .contains(stop.code)
        }
    }

    private let core: Core
    private let services: Services
    private var connection: Connection?
    private var state = SyncJournal.State()
    private var status = Status()
    private var schedule = SyncSchedule()
    private var locked = false
    private var queue: [CheckedContinuation<Void, Never>] = []
    private var access = StorageAccess.unavailable
    private var needsSave = false
    private var now: Date { services.clock.now }

    init(core: Core, services: Services) {
        self.core = core
        self.services = services
    }

    func current() -> Status {
        var snapshot = status
        snapshot.access = needsSave ? .unavailable : access
        snapshot.enabled = state.enabled && available
        snapshot.notBefore = state.notBefore
        snapshot.retryAt = schedule.retryAt
        snapshot.pending = state.pending
        snapshot.notice = state.notice
        snapshot.stop = state.stop
        return snapshot
    }

    private var available: Bool {
        access == .loaded && !needsSave && status.unreadable == nil && state.pending == nil && connection != nil
    }

    func due() -> Bool {
        guard available, state.enabled, state.stop == nil, !locked, let next = schedule.next else { return false }
        return now >= next
    }

    func changed() { schedule.changed(at: now) }
    func resume() { schedule.requested(at: now) }

    func acknowledge() async {
        await exclusive {
            state.notice = nil
            persist()
        }
    }

    func load() async -> Status {
        await exclusive {
            do {
                if needsSave { try save() }
                let previousID = state.device
                access = .unavailable
                let saved: SyncJournal.State?
                do { saved = try services.journal.load() }
                catch let error as DecodingError {
                    // Discard any old in-memory intent. Leave the journal on
                    // disk untouched until the user confirms recovery.
                    state = SyncJournal.State()
                    _ = try services.pairing.read()
                    access = .damagedJournal
                    throw error
                }
                state = saved ?? SyncJournal.State(enabled: services.preferences.bool(forKey: "CloudSyncEnabled"))
                try restorePause()
                status.unreadable = nil
                // A verified, previously requested local deletion can be
                // retried even when a damaged credential cannot be parsed.
                if state.pending?.change == .forgetting {
                    access = .loaded
                    try await forgetLocally()
                    return
                }
                let credential = try services.pairing.read()
                access = .loaded
                let savedConnection = try credential.map { try JSONDecoder().decode(Connection.self, from: $0) }
                let identity = savedConnection?.deviceID.lowercased()
                let account = try savedConnection?.validated()
                if saved == nil {
                    state.device = identity
                    state.enabled = state.enabled && identity != nil
                    try save()
                }
                if let pending = state.pending {
                    switch pending.change {
                    case .joining:
                        if let identity {
                            guard pending.device == identity else { throw Problem("The paired device changed during setup.") }
                            try completeJoin(identity)
                        } else {
                            // Without a successful join reply the previous
                            // binding is unknown. Never unbind it on a guess.
                            try await undoJoin(pending)
                        }
                    case .revoking:
                        // The relay may already have processed the request.
                        // Leave sync off. Never repeat a revoke implicitly.
                        state.enabled = false
                        state.notice = "Revocation may have been interrupted. Check the device list before enabling sync or forgetting this pairing."
                        state.pending = nil
                        try save()
                    case .forgetting: preconditionFailure("Handled before reading credentials")
                    }
                }
                guard state.device == identity else { throw Problem("The saved device identity does not match the sync state.") }
                // A temporary Keychain failure hides the account but says
                // nothing about the previous poll's unresolved problems.
                if identity != previousID { status = Status() }
                connection = savedConnection
                status.account = account
                status.pendingFailure = nil
            } catch {
                connection = nil
                status.account = nil
                status.devices = nil
                let message: String
                if access == .unavailable, let failure = error as? KeychainReadError,
                   failure.cannotDecode, await services.system.protectedDataAvailable {
                    access = .damagedCredential
                    message = "Keychain cannot decode the pairing. History expiry and attachment cleanup are paused. Restart your iPhone and check sync storage again before forgetting the pairing."
                } else {
                    message = state.pending == nil ? "Check sync storage and try again. " + readable(error) : readable(error)
                }
                if let pending = state.pending {
                    status.pendingFailure = [pending.failure, message].compactMap { $0 }.joined(separator: " ")
                } else {
                    status.unreadable = message
                }
            }
        }
        return current()
    }

    // A wall-clock correction can make a valid saved pause years long.
    // Persist the correction so relaunching cannot restart the full wait.
    private func restorePause() throws {
        let ceiling = now.addingTimeInterval(TimeInterval(SyncSchedule.maximumPause))
        schedule.notBefore = state.notBefore.map { min($0, ceiling) }
        if state.notBefore != schedule.notBefore {
            state.notBefore = schedule.notBefore
            try save()
        }
    }

    // MARK: Sync

    func sync(_ trigger: Trigger) async -> Outcome {
        let expected = state.device
        return await exclusive {
            guard !Task.isCancelled, available, state.enabled, expected == state.device,
                  let connection, schedule.allowed(at: now) else { return .skipped }
            if state.stop != nil && trigger != .user { return .skipped }
            switch trigger {
            case .automatic:
                guard let next = schedule.next, now >= next else { return .skipped }
            case .background:
                if let retry = schedule.retryAt, now < retry { return .skipped }
            case .user:
                schedule.requested(at: now)
            }
            schedule.started()
            do {
                let reply = try await network { bridge in
                    try bridge.call("sync", ["config": connection.config], as: SyncReply.self)
                }
                let finished = now
                schedule.succeeded(at: finished, more: reply.more, retryAfter: reply.retryAfter)
                state.stop = nil
                state.notBefore = schedule.notBefore
                status.failure = nil
                status.health = Self.report(reply, now: finished)
                status.lastSynced = finished
                status.more = reply.more
                status.loading = reply.loading
                persist()
                return needsSave ? .failed : .succeeded
            } catch {
                let code = SyncSchedule.code(of: error)
                if schedule.failed(code, at: now) == .stop {
                    stop(error)
                } else if code != .busy {
                    status.failure = SyncFailure(error)
                }
                return .failed
            }
        }
    }

    static func report(_ reply: SyncReply, now: Date) -> [CoreProblem] {
        var problems = reply.problems
        func replace(_ code: String, _ message: String) {
            problems.removeAll { $0.code == code }
            problems.append(CoreProblem(code: code, message: message))
        }
        if reply.quarantined > 0 {
            let count = reply.quarantined == 1 ? "1 synced change was" : "\(reply.quarantined) synced changes were"
            replace("quarantined", "\(count) set aside. Other changes can still sync. Check for an update.")
        }
        if let since = reply.overdueSince {
            let time = reply.serverTime.map { Double($0) } ?? now.timeIntervalSince1970
            let left = min(14, max(0, Int(ceil(14 - (time - Double(since)) / 86400))))
            let deadline = left == 0 ? "The grace period has ended."
                : "\(left) day\(left == 1 ? "" : "s") left in the 14-day grace period."
            replace("archive_overdue", "The relay last reported unconfirmed items. \(deadline) Open Draupnir on the device that keeps the archive. The relay can delete overdue items after the grace period.")
        }
        if let wait = reply.retryAfter {
            replace("rate_limited", "Sync will pause for \(SyncSchedule.pause(wait)) seconds.")
        }
        return problems
    }

    // MARK: Devices

    func refreshDevices(explicit: Bool) async -> Status {
        let expected = state.device
        await exclusive {
            guard !Task.isCancelled, available, expected == state.device, let connection,
                  explicit ? current().canCheckDevices : (state.enabled && state.stop == nil) else { return }
            // Explicit device administration must remain usable to revoke
            // a lost phone, even when history sync is throttled.
            guard explicit || schedule.allowed(at: now) else { return }
            do {
                let items = try await network { bridge in
                    struct Devices: Decodable { let items: [Device] }
                    return try bridge.call("devices", ["config": connection.config], as: Devices.self).items
                }
                guard items.allSatisfy({ $0.current == ($0.id.lowercased() == expected) }),
                      Set(items.map { $0.id.lowercased() }).count == items.count else {
                    throw Problem("The relay returned inconsistent device identities.")
                }
                status.devices = DeviceList(items: items, confirmed: true)
                // A verified, user-requested device reply also proves a
                // protocol update succeeded. Keep history sync paused.
                if state.stop != nil {
                    state.stop = nil
                    persist()
                }
            } catch { deviceFailure(error) }
        }
        return current()
    }

    private func deviceFailure(_ error: Error) {
        status.devices = DeviceList(items: status.devices?.items ?? [], failure: SyncSchedule.message(for: error))
        if SyncSchedule.stops(SyncSchedule.code(of: error)) { stop(error) }
    }

    private func stop(_ error: Error) {
        state.stop = SyncFailure(error)
        status.failure = nil
        status.loading = nil
        status.devices?.confirmed = false
        persist()
    }

    func revoke(_ device: Device) async throws {
        let expected = state.device
        try await exclusive {
            guard available, state.stop == nil, let connection, state.device == expected,
                  let list = status.devices, list.confirmed, list.items.contains(device)
            else { throw Problem("Refresh the device list, then try again.") }
            let previous = state
            if device.current {
                try await begin(.init(change: .revoking, device: expected))
            }
            do {
                _ = try await network { bridge in
                    try bridge.call("revoke", ["config": connection.config, "deviceId": device.id])
                }
            } catch {
                state = previous
                deviceFailure(error)
                if device.current { persist() }
                throw error
            }
            if device.current {
                state.pending = .init(change: .forgetting, device: expected)
                try save()
                try await forgetLocally()
            } else {
                status.devices?.items.removeAll { $0.id == device.id }
            }
        }
    }

    // MARK: Pairing

    func join(_ code: Pairing) async throws {
        try await exclusive {
            guard access == .loaded, !needsSave, connection == nil, status.unreadable == nil,
                  state.pending == nil, state.stop == nil else {
                throw Problem("Check the existing pairing before joining.")
            }
            var pending = SyncJournal.Pending(change: .joining, restoring: code.restoring != nil)
            try await begin(pending)
            struct Joined: Decodable, Sendable { let config: String; let deviceId: String }
            let joined: Joined
            do {
                joined = try await network { bridge in
                    try bridge.call("join", ["config": code.config], as: Joined.self)
                }
            } catch {
                state.pending = nil
                switch SyncSchedule.code(of: error) {
                case .accountMismatch:
                    state.stop = SyncFailure(error)
                case .invalidPairing, .invalid, .busy, .workerOutdated, .updateRequired, .expired: break
                default:
                    if !pending.restoring { state.notice = Self.interruption(pending) }
                }
                persist()
                throw error
            }
            let identity = joined.deviceId.lowercased()
            let credential = Connection(config: joined.config, deviceID: identity)
            pending.device = identity
            state.pending = pending
            try save()
            let account: Account
            do {
                account = try credential.validated()
                guard account.endpoint == code.endpoint,
                      code.restoring == nil || code.restoring?.lowercased() == identity else {
                    throw Problem("The returned pairing did not match the confirmed identity.")
                }
                try services.pairing.save(JSONEncoder().encode(credential))
            } catch {
                let first = "The pairing could not be saved. " + readable(error)
                pending.failure = first
                state.pending = pending
                persist()
                do { try await undoJoin(pending) }
                catch {
                    let both = first + " Local cleanup also failed. " + readable(error)
                    status.pendingFailure = both
                    throw Problem(both)
                }
                throw Problem(first)
            }
            try completeJoin(identity)
            connection = credential
            status = Status(account: account)
        }
    }

    private func completeJoin(_ identity: String) throws {
        state = SyncJournal.State(device: identity, enabled: true)
        try save()
        schedule = SyncSchedule()
        schedule.requested(at: now)
    }

    private static func interruption(_ pending: SyncJournal.Pending) -> String {
        let suffix = pending.device.map { " " + Device.suffix(of: $0) } ?? ""
        if pending.restoring {
            return "Restore did not finish. Retry with your recovery copy. The existing identity\(suffix) may still be shared with another device."
        }
        return "Pairing did not finish. A device\(suffix) may be registered. Retry the same code while valid. If you abandon setup, check for that unused registration on another device."
    }

    private func undoJoin(_ pending: SyncJournal.Pending) async throws {
        if pending.device != nil {
            guard try services.pairing.read() == nil else { throw Problem("Check the saved credential before retrying setup.") }
            try await unbind()
        }
        state = SyncJournal.State(notice: [pending.failure, Self.interruption(pending)].compactMap { $0 }.joined(separator: " "))
        try save()
        status = Status()
        schedule = SyncSchedule()
    }

    func forget(expected: StorageAccess) async throws {
        try await exclusive {
            guard current().canForget, access == expected, await services.system.protectedDataAvailable else {
                throw Problem("Read the sync state again before forgetting the pairing.")
            }
            if access == .damagedCredential {
                // A decode failure is evidence, not proof, of damage. Stop
                // if the credential recovered or access became uncertain.
                access = .unavailable
                do {
                    _ = try services.pairing.read()
                    throw Problem("Keychain access changed. Check sync storage again.")
                } catch let failure as KeychainReadError where failure.cannotDecode {
                    guard await services.system.protectedDataAvailable else { throw failure }
                }
            }
            // Commit the user's decision before changing keys or bindings.
            if state.pending?.change != .forgetting {
                try await begin(.init(change: .forgetting, device: state.device))
            }
            access = .loaded
            status.unreadable = nil
            do { try await forgetLocally() }
            catch {
                status.pendingFailure = "Forgetting the pairing did not finish. " + readable(error)
                throw error
            }
        }
    }

    private func begin(_ pending: SyncJournal.Pending) async throws {
        state.pending = pending
        state.enabled = false
        try save()
        if pending.change != .forgetting { try await core.beginPairingChange() }
    }

    private func forgetLocally() async throws {
        // Each step can be repeated after an interrupt. This is purely
        // local, including when removing a credential fails.
        try await core.beginPairingChange()
        try await unbind()
        try services.pairing.forget()
        guard try services.pairing.read() == nil else { throw Problem("The credential is still present.") }
        connection = nil
        schedule = SyncSchedule()
        status = Status()
        state = SyncJournal.State()
        try save()
    }

    private func unbind() async throws {
        _ = try await network { try $0.call("forgetAccount") }
    }

    func setEnabled(_ on: Bool) async {
        let expected = state.device
        await exclusive {
            guard available, expected == state.device else { return }
            state.enabled = on
            if on {
                schedule.requested(at: now)
            } else {
                status.devices = nil
                status.loading = nil
            }
            persist()
        }
    }

    // MARK: Persistence and serialization

    private func save() throws {
        do {
            try services.journal.save(state)
            needsSave = false
        } catch {
            needsSave = true
            status.unreadable = "Could not save sync state. Sync is paused. Check storage and refresh history."
            throw Problem("Sync state could not be saved.")
        }
    }

    private func persist() {
        do { try save() }
        catch { status.devices?.confirmed = false } // save recorded the storage problem
    }

    private func exclusive<T: Sendable>(_ work: () async throws -> T) async rethrows -> T {
        if locked { await withCheckedContinuation { queue.append($0) } }
        else { locked = true }
        defer {
            if queue.isEmpty { locked = false }
            else { queue.removeFirst().resume() }
        }
        return try await work()
    }

    private func network<T: Sendable>(_ work: @escaping @Sendable (Bridge) throws -> T) async throws -> T {
        let bridge = services.bridge
        return try await Task.detached(priority: .userInitiated) { try work(bridge) }.value
    }
}
