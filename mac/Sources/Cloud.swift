import AppKit

/// History sync (docs/sync.md). Credentials live in the profile's key store.
/// Every sync operation runs on one serial queue, so a request from Settings
/// waits for a running sync instead of failing, and a timed sync never
/// overlaps another. Sync runs when the drawer opens, about 2 s after a local
/// change and every 60 s while it is on, but never before the relay allows or
/// a failure's backoff ends.
///
/// Pairing, joining, forgetting, revoking this Mac and turning sync off each
/// advance `epoch` before they start, so a request queued earlier never runs
/// afterwards. Transitions that change several Keychain items record their
/// intent first (`CloudRecord`), so one that stops half way is offered again,
/// also after a relaunch, instead of being forgotten.
final class Cloud {
    enum State: Equatable {
        /// The Keychain could not say whether this Mac is paired or sync is
        /// on. Nothing reaches the relay and maintenance waits.
        case unknown
        /// No credentials on this Mac.
        case unpaired
        /// Paired; sync is off.
        case off
        case on
        /// The relay rejected this device's credentials. Sync stops until the pairing is forgotten.
        case revoked
        /// A transition stopped half way.
        case cleanup(Cleanup)
    }

    enum Cleanup: Equatable {
        /// Forgetting the pairing did not finish; the credentials may still be here.
        case forget
        /// This Mac paired, but its credential could not be stored. It is kept in memory meanwhile.
        case store
    }

    /// A request queued before a transition, which therefore never ran.
    struct Superseded: Error {}

    /// Shown in Settings, word for word on every platform.
    static let explanation = "Sync history between your devices (end-to-end encrypted). Copies from your other "
        + "devices appear in this drawer. Sensitive Vault items, possible secrets, local files and agent slots "
        + "never leave this device."

    /// The wait after `busy`: another sync call held the core for a moment.
    static let contention: TimeInterval = 5

    private unowned let app: App
    private let call: (JSON) throws -> JSON
    private let confirmForget: () -> Bool
    private let network = DispatchQueue(label: "Draupnir.cloud", qos: .utility)
    private let epoch = Epoch()
    private let now: () -> Date
    private var timer: Timer?
    private var syncing = false
    /// Keep sync retention rules while automatic relay requests are suspended.
    private(set) var halted = false
    /// The drawer opened or history changed while a sync ran.
    private var again = false
    /// The wait after a failed sync: 30 s, doubling to 15 minutes.
    private var backoff: TimeInterval = 0
    /// The earliest time this account may sync: the relay's `retryAfter` or the backoff.
    private var notBefore: Date?
    private var lastSynced: Date?
    /// What a newest-first catch-up has yet to bring, from the last sync that
    /// answered. Nil whenever sync is not running, since nothing arrives then.
    private(set) var loading: SyncReport.Loading?
    /// A credential `bootstrap` or `join` returned that could not be stored (`Cleanup.store`).
    private var unstored: CloudRecord.Pending?
    private(set) var state = State.unknown
    /// The stored credential was set up on this Mac, and the relay has not accepted it yet.
    private(set) var enrolling = false
    /// A transition is running; Settings disables its actions meanwhile.
    private(set) var transitioning = false
    /// Called after `state` or `status` changes, to redraw Settings.
    var changed: () -> Void = {}
    /// Called after this Mac joined or revoked a device, so a device list on screen loads again.
    var devicesChanged: () -> Void = {}
    private(set) weak var pairingPanel: PairingPanel?
    var enabled: Bool { state == .on }
    /// Whether maintenance may treat sync as on; nil while that is unknown,
    /// so maintenance waits instead of expiring what sync may still need.
    var maintenance: Bool? { state == .unknown || transitioning ? nil : enabled }

    /// The mode can change while a batch waits behind an unrelated request.
    func maintenanceBatch() -> (() throws -> JSON)? {
        guard let maintenance else { return nil }
        let started = epoch.current
        return { [epoch, call] in
            guard epoch.current == started else { throw Superseded() }
            return try call(["op": "maintain", "syncEnabled": maintenance])
        }
    }
    /// When the next timed sync runs.
    var nextSync: Date? { timer?.fireDate }
    private var keys: KeyStore { app.profile.keys }

    init(_ app: App, now: @escaping () -> Date = Date.init, call: @escaping (JSON) throws -> JSON = Core.call,
         confirmForget: @escaping () -> Bool = {
             confirm("This Mac’s history belongs to an earlier pairing", "Forget that pairing here and continue? Its clips stay "
                     + "local and pending changes wait for the same account. New unpaired clips can sync to the next account.",
                     action: "Forget and Continue")
         }) {
        self.call = call
        self.confirmForget = confirmForget
        self.app = app
        self.now = now
    }

    var status: String {
        switch state {
        case .unknown: return "Sync is paused because its settings could not be read."
        case .unpaired: return "Not paired. Set up the first device, or join with a pairing code from a paired device."
        case .off where enrolling: return "Paired. Sync is off. Enroll this Mac on your relay, then turn sync on."
        case .off: return "Paired. Sync is off."
        case .revoked: return "This device was revoked, so sync has stopped. Forget the pairing to pair it again."
        case .cleanup(.forget): return "Forgetting the pairing on this Mac did not finish."
        case .cleanup(.store): return "This Mac paired, but its credential could not be saved in the Keychain."
        case .on:
            if syncing { return "Syncing…" }
            if let failure = app.problems.entries[.sync]?.first { return failure.message }
            guard let lastSynced else { return "Sync is on." }
            return "Sync is on. Last synced at \(lastSynced.formatted(date: .omitted, time: .shortened))."
        }
    }

    /// Read whether this Mac is paired, how far its last transition got and
    /// whether sync is on. When the Keychain cannot say, the state is
    /// unknown and nothing is written.
    func restore() {
        guard !transitioning else { return }
        epoch.advance()
        do {
            guard let config = try keys.read(.cloud) else {
                enrolling = false
                app.problems.clear(.sync)
                return set(.unpaired)
            }
            let tag = KeyItem.tag(of: config)
            // A record about an earlier credential does not apply.
            let record = try keys.read(.cloudState).map { try CloudRecord(stored: $0) }.flatMap { $0.tag == tag ? $0 : nil }
            enrolling = record?.mark == .enrolling
            switch record?.mark {
            case .revoked?: revoked(record: false)
            case .forgetting?: stopped(.forget)
            case .enrolling?, nil:
                let enabled = try keys.read(.cloudEnabled)
                // Keep a continuing outage's original deadline across restarts.
                let active = enabled == tag || enabled == "enabled"
                if !active || app.problems.entries[.sync]?.first?.action != nil {
                    app.problems.clear(.sync)
                }
                // "enabled" is what versions before per-credential records stored.
                set(active ? .on : .off)
            }
        } catch {
            stop()
            set(.unknown)
            app.problems.report(.sync, code: "error", "Sync is paused because its settings could not be read. "
                                + error.localizedDescription, action: .init(title: "Try Again") { [weak self] in self?.app.resume() })
        }
    }

    // MARK: Schedule

    /// The drawer opened or the Mac woke.
    func syncNow() { schedule(0) }

    /// History changed on this Mac.
    func modified() { schedule(SyncReport.soon) }

    /// Sync after `delay`, but not before `notBefore`.
    private func schedule(_ delay: TimeInterval) {
        guard state == .on, !transitioning, !halted else { return }
        if syncing {
            again = true
            return
        }
        var fire = now().addingTimeInterval(delay)
        if let notBefore, notBefore > fire { fire = notBefore }
        if let timer, timer.fireDate <= fire { return }
        timer?.invalidate()
        let timer = Timer(fire: fire, interval: 0, repeats: false) { [weak self] _ in
            self?.timer = nil
            self?.sync()
        }
        // Also while a dialog is open.
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    private func sync() {
        guard state == .on, !syncing, !transitioning, !halted else { return }
        syncing = true
        again = false
        changed()
        let started = epoch.current
        request("sync", epoch: started) { [weak self] result in
            guard let self else { return }
            self.syncing = false
            // Turned off, forgotten or revoked meanwhile.
            guard started == self.epoch.current, self.state == .on else {
                // A re-enable while the old request was running set "again".
                if self.again { self.syncNow() }
                return self.changed()
            }
            self.synced(result)
        }
    }

    /// What a sync that ran while sync was on returned.
    func synced(_ result: Result<JSON, Error>) {
        // The sync that just ended replaces any sync planned before it.
        timer?.invalidate()
        timer = nil
        do {
            let report = try SyncReport(result.get(), now: now())
            backoff = 0
            notBefore = report.retryAfter.map { now().addingTimeInterval($0) }
            lastSynced = now()
            if enrolling { enrolled() }
            app.problems.clear(.sync)
            app.problems.set(.syncReport, report.problems)
            loading = report.loading
            app.drawer?.changed()
            changed()
            schedule(report.delay(changedMeanwhile: again))
        } catch {
            syncFailed(error)
        }
    }

    private func syncFailed(_ error: Error) {
        switch error.coreCode {
        case .unauthorized? where !enrolling:
            return revoked(record: true)
        case .busy?:
            // Not a failure of this account: try again shortly, without backing off.
            changed()
            return schedule(Cloud.contention)
        default:
            break
        }
        if let code = error.coreCode, code.stopsSync {
            stop()
            halted = true
            let action: Problems.Action
            let detail: String
            if code == .updateRequired {
                if let updater = app.updater {
                    action = .init(title: "Check for Updates…") { [weak updater] in updater?.checkForUpdates(nil) }
                } else {
                    action = .init(title: "Update Instructions…") { [weak self] in
                        self?.app.alert("This build cannot update itself. Install a newer signed release of Draupnir and reopen it to resume sync.")
                    }
                }
                detail = error.localizedDescription
            } else {
                action = .init(title: "Forget Pairing…") { [weak self] in self?.forget() }
                switch code {
                case .accountMismatch: detail = "This history belongs to another account. Pair again with the original account."
                case .invalid: detail = "The sync request was invalid. Check the relay and pairing before trying again."
                default: detail = error.localizedDescription
                }
            }
            app.problems.report(.sync, code: code.rawValue, "Automatic sync paused. " + detail, action: action)
            return changed()
        }
        // A rolling relay upgrade can temporarily leave an older Worker in service.
        backoff = error.coreCode == .workerOutdated ? 900 : min(max(30, backoff * 2), 900)
        notBefore = now().addingTimeInterval(backoff)
        if error.coreCode == .unauthorized {
            // Expected until the relay's owner enrolls this Mac, so not the urgent `unauthorized`.
            app.problems.report(.sync, code: "error", "The relay has not accepted this Mac yet. Enroll it on your relay "
                                + "(Settings › Sync › Show Enrollment Details).")
        } else {
            app.problems.report(.sync, code: error.coreCode?.rawValue ?? "error", "Sync failed: \(error.localizedDescription)")
        }
        changed()
        schedule(backoff)
    }

    /// The relay rejected this Mac. With `record`, the Keychain remembers it
    /// for this credential, so a relaunch does not try again.
    private func revoked(record: Bool) {
        epoch.advance()
        stop()
        if record {
            do {
                if let config = try keys.read(.cloud) {
                    try keys.set(.cloudState, CloudRecord(.revoked, tag: KeyItem.tag(of: config)).stored)
                    app.problems.clear(.syncKeychain)
                }
            } catch {
                app.problems.report(.syncKeychain, code: "error", "Draupnir could not record that this Mac was revoked, so it "
                                    + "tries to sync again after a restart. \(error.localizedDescription)")
            }
        }
        set(.revoked)
        app.problems.clear(.syncReport)
        app.problems.report(.sync, code: CoreError.Code.unauthorized.rawValue, "This device was revoked, so sync has stopped.",
                            action: .init(title: "Forget Pairing…") { [weak self] in self?.forget() })
    }

    /// The relay answered this Mac's credential, so it is enrolled.
    private func enrolled() {
        enrolling = false
        do {
            try keys.delete(.cloudState)
            app.problems.clear(.syncKeychain)
        } catch {
            app.problems.report(.syncKeychain, code: "error", "Draupnir could not record that this Mac is enrolled on the relay. "
                                + error.localizedDescription)
        }
    }

    /// Stop timed syncs. `notBefore` stays: it belongs to the account.
    private func stop() {
        timer?.invalidate()
        timer = nil
        backoff = 0
        again = false
        clearLoading()
    }

    private func set(_ state: State) {
        self.state = state
        if state != .on {
            halted = false
            clearLoading()
        }
        changed()
    }

    /// Nothing more arrives once sync stops, so the drawer drops its loading row.
    private func clearLoading() {
        guard loading != nil else { return }
        loading = nil
        app.drawer?.changed()
    }

    // MARK: Requests

    /// Run a sync operation with the stored configuration, after the one
    /// running, unless a transition started since `epoch` was read.
    /// `completion` runs on the main thread.
    private func request(_ op: String, _ fields: JSON = [:], epoch started: Int,
                         completion: @escaping (Result<JSON, Error>) -> Void) {
        guard !transitioning else { return completion(.failure(Superseded())) }
        let keys = keys, epoch = epoch, call = call
        network.async {
            let result = Result { () throws -> JSON in
                guard started == epoch.current else { throw Superseded() }
                guard let config = try keys.read(.cloud) else { throw Failure("Pair this Mac first.") }
                guard started == epoch.current else { throw Superseded() }
                var request = fields
                request["op"] = op
                request["config"] = config
                return try call(request)
            }
            DispatchQueue.main.async { completion(started == epoch.current ? result : .failure(Superseded())) }
        }
    }

    /// Run `steps` on the sync queue after the request in flight and instead
    /// of every request queued before. Timed syncs stop; `done` decides the
    /// state that follows.
    private func transition<T>(_ steps: @escaping (KeyStore) throws -> T, done: @escaping (Result<T, Error>) -> Void) {
        epoch.advance()
        stop()
        transitioning = true
        changed()
        let keys = keys
        network.async { [weak self] in
            let result = Result { try steps(keys) }
            DispatchQueue.main.async {
                self?.transitioning = false
                done(result)
                self?.changed()
            }
        }
    }

    /// The outcome of something the user asked for: a revoked device stops
    /// syncing; other failures are shown in a dialog. A superseded request
    /// gave way to the user's own later choice and needs no answer.
    private func finished(_ result: Result<JSON, Error>, then: (JSON) throws -> Void) {
        do { try then(result.get()) } catch is Superseded {} catch {
            if error.coreCode == .unauthorized && !enrolling && (state == .on || state == .off) { revoked(record: true) }
            app.alert(error.localizedDescription)
        }
    }

    private func endpoint() throws -> String {
        guard let config = try keys.read(.cloud) else { throw Failure("Pair this Mac first.") }
        return try Pairing.endpoint(of: config)
    }

    // MARK: What the user does in Settings

    /// Authentication and modal alerts can run the main loop. A decision
    /// applies only to the same pairing, while this Mac is still unlocked.
    func currentDecision() -> () -> Bool {
        let locks = app.locks, started = epoch.current
        return { [weak self] in
            guard let self else { return false }
            return self.app.locks == locks && self.epoch.current == started && !self.transitioning
        }
    }

    /// Settings › Try Again after the sync settings could not be read.
    func tryAgain() { app.resume() }

    /// Create the first device of a new history on the user's own relay.
    func setUp() {
        let current = currentDecision()
        authenticate("Set up encrypted history sync") { [weak self] _ in
            guard let self, current(), self.state == .unpaired else { return }
            let input = NSTextField(frame: NSRect(x: 0, y: 0, width: 420, height: 24))
            input.placeholderString = "https://relay.example.org"
            guard confirm("Set up the first device", "Enter the HTTPS address of your own relay (see the Worker’s README).",
                          action: "Continue", accessory: input), current() else { return }
            let url = input.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            guard confirm("Create the first device?", "\(url)\n\nSync stays off until you turn it on.", action: "Create"), current() else { return }
            self.connect(["op": "bootstrap", "url": url]) { [weak self] in self?.presentEnrollment() }
        }
    }

    /// The device id and enrollment fingerprint the relay's owner enrolls,
    /// after authenticating. Neither is secret: enrolling also needs the
    /// credential, which stays here.
    func showEnrollment() {
        let current = currentDecision()
        authenticate("Show this Mac’s enrollment details") { [weak self] _ in
            if current() { self?.presentEnrollment() }
        }
    }

    private func presentEnrollment() {
        do {
            guard let config = try keys.read(.cloud),
                  let record = try keys.read(.cloudState).map({ try CloudRecord(stored: $0) }),
                  record.mark == .enrolling, record.tag == KeyItem.tag(of: config), let fingerprint = record.fingerprint
            else { throw Failure("This Mac has no enrollment to finish.") }
            let field = label(fingerprint, 13)
            field.isSelectable = true
            field.sizeToFit()
            confirm("Enroll this device", "In your Worker project, run npm run enroll -- \(try Pairing.device(of: config)) "
                    + "and supply this enrollment fingerprint on standard input. Then turn sync on.", accessory: field)
        } catch { app.alert(error.localizedDescription) }
    }

    /// Join a history with a pairing code from a paired device.
    func join() {
        let current = currentDecision()
        authenticate("Join encrypted history sync") { [weak self] _ in
            guard let self, current(), self.state == .unpaired else { return }
            let input = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 420, height: 24))
            guard confirm("Enter a pairing code", "On a paired device, choose Pair Another Device in Draupnir’s sync "
                          + "settings and copy its pairing code. Bring it to this computer over a private channel you trust and "
                          + "paste it here.", action: "Continue", accessory: input), current() else { return }
            let code = input.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            input.stringValue = ""
            let endpoint: String
            do { endpoint = try Pairing.endpoint(of: code) } catch { return self.app.alert(error.localizedDescription) }
            guard confirm("Join the history at this relay?", "\(endpoint)\n\nJoin only a relay you set up yourself. "
                          + "Sync stays off until you turn it on.", action: "Join"), current() else { return }
            self.connect(["op": "join", "config": code]) { [weak self] in
                guard let self else { return }
                let joined = self.currentDecision()
                self.devicesChanged()
                if confirm("This Mac joined your history", "Turn sync on now?", action: "Turn On Sync", cancel: "Not Now"), joined() {
                    self.enable()
                }
            }
        }
    }

    /// `bootstrap` or `join`, then store the credential the core returns,
    /// never the code. A new pairing starts with sync off. When storing
    /// fails, the credential is kept in memory and Settings offers to save it
    /// again or forget the pairing. When the history still belongs to an
    /// earlier pairing (one whose credential was lost), the user may forget
    /// it first.
    func connect(_ request: JSON, forgetFirst: Bool = false, then: @escaping () -> Void) {
        guard !transitioning, state == .unpaired else { return }
        enum Outcome { case stored, unstored(CloudRecord.Pending, Error) }
        let locks = app.locks
        transition({ [call] keys -> Outcome in
            guard try keys.read(.cloud) == nil else { throw Failure("Pairing changed. Check this Mac’s sync settings.") }
            // Records about an earlier pairing must not apply to this one.
            try keys.delete(.cloudEnabled)
            try keys.delete(.cloudState)
            if forgetFirst { _ = try call(["op": "forgetAccount"]) }
            let reply = try call(request)
            let pending = CloudRecord.Pending(config: try reply.required("config"),
                                              fingerprint: request.string("op") == "bootstrap" ? try reply.required("digest") : nil)
            do {
                try pending.store(keys)
                return .stored
            } catch { return .unstored(pending, error) }
        }) { [weak self] result in
            guard let self else { return }
            switch result {
            case .success(.stored):
                self.paired(enrolling: request.string("op") == "bootstrap")
                if locks == self.app.locks { then() }
            case .success(.unstored(let pending, let error)):
                self.unstored = pending
                self.enrolling = pending.fingerprint != nil
                self.stopped(.store, error)
            case .failure(let error) where error.coreCode == .accountMismatch && !forgetFirst:
                self.restore()
                let current = self.currentDecision()
                guard self.state == .unpaired, locks == self.app.locks, self.confirmForget(), current() else { return }
                self.connect(request, forgetFirst: true, then: then)
            case .failure(let error):
                self.restore()
                self.app.alert(error.localizedDescription)
            }
        }
    }

    private func paired(enrolling: Bool) {
        app.problems.clear(.syncKeychain)
        unstored = nil
        notBefore = nil
        lastSynced = nil
        self.enrolling = enrolling
        app.problems.clear(.sync)
        app.problems.clear(.syncReport)
        set(.off)
    }

    /// Settings › Try Saving Again, after a credential could not be stored.
    func storeAgain() {
        guard !transitioning, state == .cleanup(.store), let pending = unstored else { return }
        do {
            try pending.store(keys)
            paired(enrolling: pending.fingerprint != nil)
        } catch { stopped(.store, error) }
    }

    /// A transition stopped half way: say so, with the way to finish it.
    private func stopped(_ cleanup: Cleanup, _ error: Error? = nil) {
        stop()
        set(.cleanup(cleanup))
        let detail = error.map { " " + $0.localizedDescription } ?? ""
        switch cleanup {
        case .forget:
            app.problems.report(.sync, code: "error", "Forgetting the pairing on this Mac did not finish.\(detail)",
                                action: .init(title: "Finish Forgetting") { [weak self] in self?.forgetPairing() })
        case .store:
            app.problems.report(.sync, code: "error", "This Mac paired, but its credential could not be saved in the "
                                + "Keychain.\(detail)", action: .init(title: "Try Saving Again") { [weak self] in self?.storeAgain() })
        }
    }

    func turnOn() {
        guard state == .off, !transitioning else { return }
        let endpoint: String
        do { endpoint = try self.endpoint() } catch { return app.alert(error.localizedDescription) }
        let current = currentDecision()
        authenticate("Turn on encrypted history sync") { [weak self] _ in
            guard current(), confirm("Turn on sync?", "\(Cloud.explanation)\n\nRelay: \(endpoint)", action: "Turn On"), current() else { return }
            self?.enable()
        }
    }

    /// Turn sync on for the stored credential, after the user agreed.
    func enable() {
        guard state == .off, !transitioning else { return }
        do {
            guard let config = try keys.read(.cloud) else { throw Failure("Pair this Mac first.") }
            try keys.set(.cloudEnabled, KeyItem.tag(of: config))
            epoch.advance()
            app.problems.clear(.sync)
            set(.on)
            syncNow()
        } catch { app.alert(error.localizedDescription) }
    }

    func turnOff() {
        let current = currentDecision()
        guard state == .on, !transitioning,
              confirm("Turn off sync?", "Local history and the pairing stay on this Mac.", action: "Turn Off"), current() else { return }
        disable()
    }

    /// Turn sync off at once: nothing queued before runs afterwards.
    func disable() {
        guard state == .on, !transitioning else { return }
        epoch.advance()
        stop()
        set(.off)
        app.problems.clear(.sync)
        app.problems.clear(.syncReport)
        do { try keys.delete(.cloudEnabled) } catch {
            app.problems.report(.sync, code: "error", "Sync is off, but that could not be saved, so it turns on again "
                                + "after a restart. \(error.localizedDescription)",
                                action: .init(title: "Try Again") { [weak self] in self?.saveDisabled() })
        }
    }

    private func saveDisabled() {
        guard !transitioning, state == .off else { return }
        do {
            try keys.delete(.cloudEnabled)
            app.problems.clear(.sync)
        } catch { app.alert(error.localizedDescription) }
    }

    /// Make a one-time pairing code and show it as a QR code. Nothing is
    /// shown when the screen locked, the Mac slept or the pairing changed
    /// meanwhile, and the code is withdrawn when that happens while it shows.
    func pair() {
        guard state == .on || state == .off, !transitioning else { return }
        let endpoint: String
        do { endpoint = try self.endpoint() } catch { return app.alert(error.localizedDescription) }
        let current = currentDecision(), started = epoch.current
        authenticate("Make a pairing code") { [weak self] _ in
            guard current(), confirm("Pair another device?", "Draupnir makes a one-time pairing code for \(endpoint). It works once, "
                                     + "within 10 minutes. Anyone who has it can join your history.", action: "Make Code"), current() else { return }
            self?.request("pair", epoch: started) { result in
                guard current() else { return }
                self?.finished(result) { reply in
                    guard let expires = reply["expires"] as? NSNumber else { throw Failure("Invalid pairing reply") }
                    let deadline = Date(timeIntervalSince1970: expires.doubleValue)
                    let panel = PairingPanel(code: try reply.required("code"), expires: deadline, showing: current) { code, done in
                        self?.app.io.copy(item: ["kind": "text", "text": code], concealed: true, expires: deadline, completion: done)
                    }
                    self?.pairingPanel = panel
                    panel.present()
                }
            }
        }
    }

    /// The devices paired with this history. A request a transition overtook
    /// fails with `Superseded`.
    func devices(completion: @escaping (Result<[SyncDevice], Error>) -> Void) {
        let started = epoch.current
        request("devices", epoch: started) { [weak self] result in
            guard let self else { return }
            guard started == self.epoch.current else { return completion(.failure(Superseded())) }
            switch result {
            case .success where self.enrolling: self.enrolled()
            case .failure(let error) where error.coreCode == .unauthorized && !self.enrolling:
                self.revoked(record: true)
            default: break
            }
            completion(result.flatMap { reply in Result { try SyncDevice.list(reply) } })
        }
    }

    /// Revoke a device, this Mac included. Revoking this Mac also forgets its pairing.
    func revoke(_ device: SyncDevice) {
        let current = currentDecision(), started = epoch.current
        authenticate("Revoke a device") { [weak self] _ in
            guard let self, current(), confirm(device.revokeTitle, device.revokeMessage, action: "Revoke"), current()
            else { return }
            if device.current { return self.revokeThisMac(device) }
            self.request("revoke", ["deviceId": device.id], epoch: started) { [weak self] result in
                self?.finished(result) { _ in self?.devicesChanged() }
            }
        }
    }

    /// The core forgets the account once it revoked this Mac; then the
    /// credentials go. If removing them fails, forgetting is left to finish.
    func revokeThisMac(_ device: SyncDevice) {
        guard !transitioning, device.current, state == .on || state == .off else { return }
        enum Outcome { case done, credentialsKept(Error) }
        transition({ [call] keys -> Outcome in
            guard let config = try keys.read(.cloud) else { throw Failure("Pair this Mac first.") }
            // The core can unbind before the next Keychain write. A crash or
            // uncertain network failure must not restart this pairing.
            try keys.delete(.cloudEnabled)
            _ = try call(["op": "revoke", "config": config, "deviceId": device.id])
            do {
                try keys.set(.cloudState, CloudRecord(.forgetting, tag: KeyItem.tag(of: config)).stored)
                try Cloud.deleteCredentials(keys)
                return .done
            } catch { return .credentialsKept(error) }
        }) { [weak self] result in
            switch result {
            case .success(.done): self?.forgotten()
            case .success(.credentialsKept(let error)): self?.stopped(.forget, error)
            case .failure(let error):
                guard let self else { return }
                self.restore()
                if self.enabled { self.syncNow() }
                self.app.alert(error.localizedDescription + (self.state == .off ? " Sync is off. Check the pairing before turning it on." : ""))
            }
        }
    }

    /// Unbind this Mac from its history so it can be paired again.
    func forget() {
        let current = currentDecision()
        guard state != .unpaired, state != .unknown, !transitioning,
              confirm("Forget the pairing on this Mac?", "Sync stops. Clips and pending changes stay here for this account. New unpaired clips may sync to the next account. "
                      + "Its credential stays valid on the relay until another device revokes it.", action: "Forget"), current()
        else { return }
        forgetPairing()
    }

    /// Record the intent, unbind the core, then remove the credentials.
    /// Running it again finishes a forget that stopped half way.
    func forgetPairing() {
        guard !transitioning, state != .unpaired, state != .unknown else { return }
        transition({ [call] keys in
            if let config = try keys.read(.cloud) {
                try keys.set(.cloudState, CloudRecord(.forgetting, tag: KeyItem.tag(of: config)).stored)
            }
            try keys.delete(.cloudEnabled)
            _ = try call(["op": "forgetAccount"])
            try Cloud.deleteCredentials(keys)
        }) { [weak self] result in
            switch result {
            case .success: self?.forgotten()
            case .failure(let error): self?.stopped(.forget, error)
            }
        }
    }

    private static func deleteCredentials(_ keys: KeyStore) throws {
        try keys.delete(.cloudEnabled)
        try keys.delete(.cloud)
        try keys.delete(.cloudState)
    }

    private func forgotten() {
        stop()
        app.problems.clear(.syncKeychain)
        unstored = nil
        enrolling = false
        notBefore = nil
        lastSynced = nil
        set(.unpaired)
        app.problems.clear(.sync)
        app.problems.clear(.syncReport)
    }
}

/// What `Keychain.Account.cloudState` says about the stored credential,
/// named by its tag: set up here and not yet accepted by the relay (with the
/// enrollment fingerprint), revoked, or being forgotten.
struct CloudRecord: Equatable {
    enum Mark: String { case enrolling, revoked, forgetting }

    /// A credential the core returned, with the enrollment fingerprint after `bootstrap`.
    struct Pending {
        let config: String
        let fingerprint: String?

        /// The enrollment record goes first, so a stored credential is never
        /// without it; until the credential is there, `restore` ignores it.
        /// Storing again after a partial failure finishes the job.
        func store(_ keys: KeyStore) throws {
            if let fingerprint {
                try keys.set(.cloudState, CloudRecord(.enrolling, tag: KeyItem.tag(of: config), fingerprint: fingerprint).stored)
            }
            if try keys.read(.cloud) != config { try keys.add(.cloud, config, nil) }
        }
    }

    let mark: Mark
    let tag: String
    let fingerprint: String?

    init(_ mark: Mark, tag: String, fingerprint: String? = nil) {
        self.mark = mark
        self.tag = tag
        self.fingerprint = fingerprint
    }

    init(stored: String) throws {
        let parts = stored.split(separator: " ").map(String.init)
        guard (2...3).contains(parts.count), let mark = Mark(rawValue: parts[0]) else {
            throw Failure("Draupnir's sync record in the Keychain is damaged.")
        }
        self.init(mark, tag: parts[1], fingerprint: parts.count == 3 ? parts[2] : nil)
    }

    var stored: String { ([mark.rawValue, tag] + (fingerprint.map { [$0] } ?? [])).joined(separator: " ") }
}

/// A counter the main thread advances and the sync queue reads.
final class Epoch {
    private let lock = NSLock()
    private var value = 0
    var current: Int { lock.withLock { value } }
    func advance() { lock.withLock { value += 1 } }
}
